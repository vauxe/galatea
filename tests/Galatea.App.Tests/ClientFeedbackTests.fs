module Galatea.App.ClientFeedbackTests

open System.Text.Json
open Expecto
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.Tui

let private act action state =
    (ClientTransition.update 0L) (ClientEvent.Act action) state |> fst

let private event notification state =
    (ClientTransition.update 0L) (ClientEvent.Received notification) state |> fst

let private query text state =
    let state, effects =
        ClientState.queryHistoryRequest
            {
                session = "s"
                view =
                    HistoryReadView.Conversation
                        { ConversationQuery.empty with
                            query = Some text
                        }
            }
            state

    let id =
        effects
        |> List.pick (function
            | ClientEffect.Send request -> Some(Request.id request)
            | _ -> None)

    state, id

let private answered id state =
    event
        (HistoryResponseFixtures.notification
            "s"
            (id, JsonFixture.objectValue [ "entries", TestJson.element ([||]: obj array) ]))
        state

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "confirmation expiry and composer input preserve newer feedback"
                <| fun () ->
                    let initial = ClientState.create "/project" "main"

                    let notify event state =
                        ClientTransition.update 0L event state |> fst

                    let set feedback = { initial with feedback = feedback }
                    let first = ClientFeedback.confirm "Copied." initial.feedback
                    let firstId = (ClientFeedback.confirmationId first).Value
                    let second = ClientFeedback.confirm "Saved." first
                    let secondId = (ClientFeedback.confirmationId second).Value

                    let expires id =
                        notify (ClientEvent.ConfirmationExpired id)

                    Expect.isGreaterThan secondId firstId "replacement has a new ID"

                    Expect.equal
                        (set second |> expires firstId).notice
                        (Some "Saved.")
                        "stale expiry leaves the new toast"

                    Expect.isNone (set second |> expires secondId).notice "matching expiry clears the toast"

                    Expect.isNone
                        (set first |> act (ClientAction.TypeComposerText "x")).notice
                        "typing clears the previous toast"

                    let offline =
                        { set first with
                            connection = ConnectionState.Disconnected
                        }

                    let draft = Galatea.Terminal.TextEditor "unsent"

                    let submitting =
                        act (ClientAction.SetEditor(ClientState.composerKey offline, draft)) offline

                    let refused = act ClientAction.ComposerEnter submitting
                    Expect.isNone (ClientFeedback.confirmationId refused.feedback) "submit clears the old confirmation"
                    Expect.isSome refused.notice "submit preserves its new notice"

                    let loading = ClientFeedback.progress "Loading text to copy…" second

                    Expect.equal
                        (set loading |> expires secondId |> act (ClientAction.TypeComposerText "x")).notice
                        (Some "Loading text to copy…")
                        "ongoing progress survives both"

                    let warning = ClientFeedback.attention "Bad avatar pack" second

                    Expect.equal
                        (set warning |> expires secondId |> act (ClientAction.TypeComposerText "x")).notice
                        (Some "Bad avatar pack")
                        "attention survives both"

                    let unresolved = initial |> act (ClientAction.Notice "Still unresolved")

                    let announced =
                        { unresolved with
                            feedback = ClientFeedback.confirm "Saved." unresolved.feedback
                        }

                    let id = (ClientFeedback.confirmationId announced.feedback).Value

                    Expect.equal
                        (expires id announced).notice
                        (Some "Still unresolved")
                        "expiry preserves condition ownership"
                testCase "typed feedback operations remain independent across conversation names"
                <| fun () ->
                    let first = ClientState.create "/project" "a:b" |> act (ClientAction.Notice "first")

                    let second =
                        { first with
                            active = ActiveSurface.Session "a"
                            lastSession = "a"
                            conversations = first.conversations.Add("a", first.conversations["a:b"])
                        }

                    let second = second |> act (ClientAction.Notice "second")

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
                                    .Add("draft-a", (view |> ConversationState.bind ("a")))
                                    .Add("B", (view |> ConversationState.bind ("b")))
                        }

                    let ready =
                        { ready with
                            panelStack =
                                PanelStack.show (
                                    { ClientPanel.create
                                          (PanelId 0L)
                                          ready.selected
                                          (PanelPage.Status StatusPanelState.init) with
                                        notice = Some(PanelNotice.Info "existing panel note")
                                    },
                                    [
                                        ClientPanel.create
                                            (PanelId 1L)
                                            ready.selected
                                            ((PanelRouter.tryCreate PanelKind.Settings "" |> Option.get)),
                                        {
                                            key = None
                                            region = FocusRegion.Panel
                                        }
                                    ]
                                )
                        }

                    let receive session text state =
                        let wire =
                            Protocol.encode (
                                ServerFrame.Problem
                                    {
                                        owner =
                                            session
                                            |> Option.map ProblemOwner.Session
                                            |> Option.defaultValue ProblemOwner.Host
                                        code = ProblemCode.Refused
                                        text = text
                                    }
                            )

                        match ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes wire with
                        | Ok notification -> event notification state
                        | Error detail -> failtest detail.text

                    let warned =
                        ready
                        |> receive (Some "a") "A cannot prepare its context"
                        |> receive (Some "b") "B exhausted its continuation allowance"
                        |> receive None "A backend-wide failure"

                    Expect.equal warned.panel ready.panel "uncorrelated failures do not alter the current panel"

                    Expect.equal
                        warned.coveredPanels
                        ready.coveredPanels
                        "uncorrelated failures do not alter idle panels"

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
                        (ClientTransition.update 0L) change state |> fst

                    let initial = ClientState.create (absolutePath "/project") "A"
                    let started = initial |> update (ClientEvent.Act(ClientAction.Copy "first"))
                    let first = started.interaction.clipboardPending.Value.operation

                    let busy, effects =
                        ClientTransition.update 0L (ClientEvent.Act(ClientAction.Copy "second")) started

                    Expect.isEmpty effects "an overlapping copy emits no effect"

                    Expect.equal
                        busy.interaction.clipboardPending
                        started.interaction.clipboardPending
                        "copy retains ownership"

                    let switched =
                        { started with
                            active = ActiveSurface.Session "B"
                            lastSession = "B"
                            conversations = started.conversations.Add("B", started.conversations["A"])
                            feedback =
                                ClientFeedback.report
                                    (FeedbackOwner.Local("test", ClientOperation.Notice))
                                    "other"
                                    (Some "B")
                                    "keep this"
                                    started.feedback
                        }

                    let failed =
                        switched
                        |> update (ClientEvent.ClipboardFinished(first, "A", Error "clipboard failed"))

                    Expect.equal failed.selected "B" "completion does not navigate"

                    Expect.equal
                        failed.feedback.conditions[FeedbackOwner.Local("A", ClientOperation.Copy)].target
                        (Some "A")
                        "failure belongs to initiating view"

                    let retry =
                        { failed with
                            active = ActiveSurface.Session "A"
                        }
                        |> update (ClientEvent.Act(ClientAction.Copy "retry"))

                    let second = retry.interaction.clipboardPending.Value.operation

                    let stale =
                        retry |> update (ClientEvent.ClipboardFinished(first, "A", Error "stale"))

                    Expect.equal
                        stale.interaction.clipboardPending
                        retry.interaction.clipboardPending
                        "stale completion cannot retire retry"

                    Expect.isFalse
                        (stale.feedback.conditions.ContainsKey(FeedbackOwner.Local("A", ClientOperation.Copy)))
                        "retry clears prior copy failure"

                    let succeeded =
                        stale
                        |> update (ClientEvent.ClipboardFinished(second, "A", Ok ClipboardDelivery.Native))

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
                        |> ClientState.validationFailed ClientOperation.Binding "Choose a model"
                        |> fst
                        |> ClientState.validationFailed ClientOperation.Budget "Choose a token budget"
                        |> fst

                    let retried = failed |> act (ClientAction.SetBinding(None, Some "fixture", None))

                    Expect.isFalse
                        (retried.feedback.conditions.ContainsKey(FeedbackOwner.Local("main", ClientOperation.Binding)))
                        "matching action retires its validation"

                    Expect.isTrue
                        (retried.feedback.conditions.ContainsKey(FeedbackOwner.Local("main", ClientOperation.Budget)))
                        "another action retains its failure"

                testCase "successful rename clears its validation without clearing unrelated feedback"
                <| fun _ ->
                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> act (ClientAction.Notice "unrelated issue")

                    let rename title state =
                        let opened = act (ClientAction.OpenPanel PanelKind.Rename) state
                        let scope = opened.panel.Value.scope

                        let edit =
                            ClientAction.PanelMessage(
                                scope,
                                PanelMsg.Rename(RenameMsg.Edit(Galatea.Terminal.TextEditor title))
                            )

                        let edited = act edit opened

                        ClientTransition.update
                            0L
                            (ClientEvent.Act(ClientAction.PanelMessage(scope, PanelMsg.Rename RenameMsg.Submit)))
                            edited

                    let invalid = rename "title" initial |> fst
                    Expect.stringContains invalid.notice.Value "Send a message" "draft cannot be renamed"

                    let created =
                        ClientDrafts.beginMessage invalid.selected "first" "hello" MessageOrigin.Composer invalid
                        |> fst
                        |> event (
                            ServerFrame.Reply(
                                HostReply.Accepted(
                                    AdmissionKind.Message,
                                    "first",
                                    (SessionTarget.ofSelector "main"),
                                    "input-real",
                                    1L
                                )
                            )
                        )

                    Expect.isFalse
                        ((ClientState.noticeDetails created).Contains "Send a message")
                        "Session admission satisfies the prerequisite"

                    let emptyTitle = rename " " created |> fst
                    Expect.stringContains emptyTitle.notice.Value "Enter a Session title" "empty title is rejected"

                    let requested, effects = rename "Title" emptyTitle

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Rename(id, _)) -> Some id
                            | _ -> None)

                    let renamed =
                        requested
                        |> event (ServerFrame.Reply(HostReply.Renamed(id, (SessionTarget.ofSelector "main"))))

                    Expect.isFalse
                        ((ClientState.noticeDetails renamed).Contains "Enter a Session title")
                        "valid retry removes its validation"

                    Expect.equal renamed.notice (Some "unrelated issue") "unrelated condition remains"

                testCase "copy completion cannot erase disconnect and dismissed details stay inspectable"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let offline =
                        (ClientTransition.update 0L) (ClientEvent.Disconnected "wire lost") initial
                        |> fst

                    let copied = act (ClientAction.Progress "Copied.") offline
                    Expect.equal copied.notice offline.notice "unresolved failure wins over success"
                    Expect.stringContains (ClientState.noticeDetails copied) "wire lost" "failure remains reachable"
                    let dismissed = act ClientAction.DismissNotice copied
                    Expect.isNone dismissed.notice "dismissal hides announcement"
                    Expect.stringContains (ClientState.noticeDetails dismissed) "wire lost" "dismissal retains source"

                    let reconnected =
                        (ClientTransition.update 0L) ClientEvent.Reconnected dismissed |> fst

                    Expect.isFalse
                        (reconnected.feedback.conditions.ContainsKey FeedbackOwner.Connection)
                        "reconnect resolves condition"

                testCase "startup notices keep distinct identities and dismissal across reconnect"
                <| fun _ ->
                    let host =
                        ServerFrame.Event(
                            HostEvent.Host
                                {
                                    instance = "host"

                                }
                        )

                    let notice index text =
                        ServerFrame.Event(HostEvent.StartupNotice("host", index, text))

                    let connected =
                        ClientState.create (absolutePath "/project") "main"
                        |> event host
                        |> event (notice 0 "Optional server unavailable.")
                        |> event (notice 1 "Plugin unavailable.")

                    Expect.equal connected.notice (Some "Optional server unavailable.") "first notice is visible"
                    let dismissed = act ClientAction.DismissNotice connected
                    Expect.equal dismissed.notice (Some "Plugin unavailable.") "the second notice remains"

                    let reconnected =
                        (ClientTransition.update 0L) ClientEvent.Reconnected dismissed
                        |> fst
                        |> event host
                        |> event (notice 0 "Optional server unavailable.")
                        |> event (notice 1 "Plugin unavailable.")

                    Expect.equal reconnected.notice (Some "Plugin unavailable.") "replayed notices keep dismissal"
                    Expect.hasLength reconnected.feedback.conditions 2 "reconnect preserves both notice identities"

                    Expect.isTrue
                        (reconnected.feedback.conditions[FeedbackOwner.StartupNotice("host", 0)].dismissed)
                        "first remains dismissed"

                testCase "obsolete query failures and successes cannot replace a newer failure"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let first, firstId = query "alpha" initial
                    let second, secondId = query "beta" first

                    let failed =
                        event
                            (ServerFrame.Problem
                                {
                                    owner = ProblemOwner.Request secondId
                                    code = ProblemCode.Refused
                                    text = "beta refused"
                                })
                            second

                    let late =
                        event
                            (ServerFrame.Problem
                                {
                                    owner = ProblemOwner.Request firstId
                                    code = ProblemCode.Refused
                                    text = "alpha refused"
                                })
                            failed

                    Expect.equal late.notice (Some "beta refused") "old failure cannot replace newer failure"
                    let third, thirdId = query "gamma" late

                    let stillFailed = answered firstId third

                    Expect.equal stillFailed.notice (Some "beta refused") "old success cannot resolve newer condition"

                    let resolved = answered thirdId stillFailed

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
                            (ServerFrame.Problem
                                {
                                    owner = ProblemOwner.Request id
                                    code = ProblemCode.Refused
                                    text = "current query refused"
                                })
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
                        (ClientTransition.update 0L) (ClientEvent.Disconnected "wire lost") requested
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
            "notification timing/unit"
            [
                testCase "unfocused notifications require five seconds unless input is needed"
                <| fun () ->
                    let notify snapshot state =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session snapshot)))
                            state
                        |> snd
                        |> List.exists (function
                            | ClientEffect.NotifyAttention _ -> true
                            | _ -> false)

                    for focused in [ true; false ] do
                        for elapsed in [ 4999L; 5000L ] do
                            let state =
                                running ()
                                |> clock (1000L + elapsed)
                                |> apply (ClientEvent.TerminalFocusChanged focused)

                            Expect.equal
                                (notify session state)
                                (not focused && elapsed >= 5000L)
                                "completion gate is conjunctive"

                            let question =
                                {
                                    id = "approval"
                                    kind = QuestionKind.Approval
                                    text = "Allow?"
                                    options = []
                                }

                            Expect.equal
                                (notify
                                    { session with
                                        state = SessionRunState.Waiting
                                        question = Some question
                                    }
                                    state)
                                (not focused)
                                "approval bypasses duration but never focus"
            ]


let tests = testList "client feedback" (existingTests @ [ Presentation.tests ])
