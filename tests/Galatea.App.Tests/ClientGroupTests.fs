module Galatea.App.ClientGroupTests

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests
open Galatea.TestSupport

let private act action state =
    ClientTransition.update 0L (ClientEvent.Act action) state

let private apply action = act action >> fst

let private receive message =
    ClientTransition.update 0L (ClientEvent.Received message)

let private note message = receive message >> fst
let private groupAction action = act (ClientAction.Group action)
let private manage action = groupAction action >> fst

let private baseState () =
    ClientState.create (Path.GetTempPath()) "private"

let private memberFixture handle : GroupMember =
    {
        session_id = handle
        workspace = GroupWorkspace.DirRw
        is_coordinator = false
        worktree_id = None
        pending_wakes = 0
        turn_active = None
        handle = handle
        muted = false
        state = None
        question = None
    }

let private agent handle state =
    { memberFixture handle with
        session_id = "session-" + handle
        turn_active = Some(state = SessionRunState.Running || state = SessionRunState.Waiting)
        state = Some state
    }

let private session sid : SessionDetail =
    {
        group_id = None
        revision = 0L
        instance = "host"
        session = sid
        selector = sid
        title = Some sid
        preview = ""
        parent = None
        root = sid
        profile = None
        workspace = WorkspaceSnapshot.Dir(Path.GetTempPath(), SnapshotAccess.ReadWrite)
        head = None
        state = SessionRunState.Idle
        stepping = false
        todos = None
        question = None
        binding =
            {
                provider = Some "openai"
                model = "echo"
                reasoning_effort = None
                tools = []
                permission_mode = SessionPermissionMode.Ask
            }
        budget_limit = None
        tokens_charged = 0L
        context =
            {
                estimated_tokens = None
                window_tokens = 4096L
            }
    }

let private group members : GroupSnapshot =
    {
        group_id = "group"
        title = "Review"

        archived = false
        created_at = 0L
        updated_at = 0L
        latest_seq = 0L
        members = members
    }

let private post (group: GroupSnapshot) seq sid handle content : GroupMessage =
    {
        group_id = group.group_id
        id = "post-" + string<int64> seq
        seq = seq
        sender =
            match sid with
            | None -> GroupSender.User
            | Some sid -> GroupSender.Agent(sid, GroupHandle.tryCreate handle |> Result.defaultWith failwith)
        content = content
        created_at = seq
    }

let private receipt message = GroupReply.Posted message

let private live (message: GroupMessage) =
    ServerFrame.Event(HostEvent.GroupMessage message)

let private sends =
    List.choose (function
        | ClientEffect.Send request -> Some request
        | _ -> None)

let private groupRequest expected effects =
    match
        sends effects
        |> List.filter (function
            | Request.Group _ -> true
            | _ -> false)
    with
    | [ Request.Group(id, request) ] ->
        Expect.equal request expected "emits the scoped Group request"
        id
    | actual -> failtestf "Expected %O, got %O" expected actual

let private listed snapshots state =
    let drawer, effects = act (ClientAction.OpenHubGroups) state
    let id = groupRequest (GroupRequest.List(None, None)) effects

    note
        (ServerFrame.Reply(id, HostReply.Group(GroupReply.Listed(List.map GroupSummary.ofSnapshot snapshots, None))))
        drawer

let private subscribe (snapshot: GroupSnapshot) state =
    let state =
        ClientRequests.registerSubscription
            (Request.Group("runtime-request", GroupRequest.Subscribe(Some snapshot.group_id)))
            state

    receive (ServerFrame.Reply("runtime-request", HostReply.Group(GroupReply.Subscribed(Some snapshot)))) state

let private enter snapshot state =
    let loading, effects =
        listed [ snapshot ] state |> groupAction (GroupAction.Open snapshot.group_id)

    let opened, received = subscribe snapshot loading
    opened, effects @ received

let private composer text (state: ClientSnapshot) =
    state
    |> apply (ClientAction.SetEditor(ClientState.composerKey state, TextEditor text))

let private groupField key value =
    apply (ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.Group key, value)))

let private problem id text =
    ServerFrame.Problem
        {
            owner = ProblemOwner.Request id
            code = ProblemCode.Refused
            text = text
        }

let private refusal id text = note (problem id text)

let private history cid posts cursor id =
    ServerFrame.Reply(
        id,
        HostReply.Group(
            GroupReply.History
                {
                    group_id = cid
                    messages = posts
                    next_after = cursor
                }
        )
    )

let private question id text options =
    {
        id = id
        kind = QuestionKind.Prompt
        text = text
        options = options
    }

let private approval id =
    { question
          id
          "Authorize shell?\nWorking directory: /project\n{\"command\":\"echo review\"}"
          [ "Deny"; "Approve once" ] with
        kind = QuestionKind.Approval
    }

let private waiting handle prompt =
    { agent handle SessionRunState.Waiting with
        question = Some prompt
    }

let private manageGroup snapshot state =
    enter snapshot state |> fst |> manage (GroupAction.Manage snapshot.group_id)

let private browserIds (state: ClientSnapshot) =
    match state.panel |> Option.map _.state with
    | Some(PanelPage.Hub _) -> state.groupSummaries |> List.map _.group_id
    | other -> failtestf "Expected Group list, got %O" other

let private withPrivateRecovery (state: ClientSnapshot) =
    { state with
        pending =
            state.pending.Add(
                "unconfirmed",
                {
                    target = "private"
                    panelScope = None
                    context = RequestContext.Message MessageOrigin.Composer
                    request =
                        Request.Message
                            {
                                id = "unconfirmed"
                                target = MessageTarget.Session "private"
                                text = "Private unconfirmed text"
                                attachments = []
                                admission = MessageAdmission.Default
                                context_only = false
                            }
                    unconfirmed = true
                    current = true
                }
            )
        drafts =
            state.drafts.Add(
                "recovered",
                PromptDraft.Recovered
                    {
                        surface = ActiveSurface.Session "private"
                        editor = TextEditor "Private recovered text"
                        attachments = []
                        admission = AdmissionState.Refused
                    }
            )
    }

let private unitTests =
    testList
        "unit"
        [
            testCase "only the last A subscription owns the baseline after A B A"
            <| fun () ->
                let fresh = { group [] with title = "current" }

                let session, requests = ClientState.prepareSubscriptions (baseState ())

                match requests with
                | [ Request.Subscribe(id, Some "private") as request ] ->
                    Expect.equal session.pending[id].request request "Session owner is installed before send"
                | _ -> failtestf "Expected the initial Session subscription, got %O" requests

                let follow target (state: ClientSnapshot) =
                    let next, requests =
                        ClientState.prepareSubscriptions
                            { state with
                                active = ActiveSurface.Group target
                            }

                    let id, request =
                        requests
                        |> List.pick (function
                            | Request.Group(id, GroupRequest.Subscribe(Some group)) as request when group = target ->
                                Some(id, request)
                            | _ -> None)

                    Expect.equal next.pending[id].request request "Group owner is installed before send"
                    Expect.isNone next.subscribedGroup "sending does not confirm the Group baseline"
                    next, id

                let first, a = follow fresh.group_id session
                let middle, b = follow "b" first
                let waiting, last = follow fresh.group_id middle
                Expect.isFalse (waiting.pending.ContainsKey a) "the first A owner retired"
                Expect.isFalse (waiting.pending.ContainsKey b) "the B owner retired"
                Expect.isEmpty (ClientState.prepareSubscriptions waiting |> snd) "one request per desired target"

                let baseline id snapshot =
                    note (ServerFrame.Reply(id, HostReply.Group(GroupReply.Subscribed(Some snapshot))))

                let current = waiting |> baseline last fresh
                let late = current |> baseline a { fresh with title = "stale" }
                Expect.equal current.subscribedGroup (Some fresh.group_id) "the matching reply confirms the baseline"
                Expect.isFalse (current.pending.ContainsKey last) "the settled Group no longer has a pending request"
                Expect.equal (late.groupView fresh.group_id).Value.snapshot.title "current" "late baseline ignored"
                Expect.equal late.pending current.pending "foreign reply cannot retire requests"

            testCase "a Group reopen retries a failed subscription only after its pending request settles"
            <| fun () ->
                let snapshot = group []
                let target = snapshot.group_id

                let loading, _ =
                    baseState () |> listed [ snapshot ] |> groupAction (GroupAction.Open target)

                let waiting, requests = ClientState.prepareSubscriptions loading

                let id =
                    requests
                    |> List.pick (function
                        | Request.Group(id, GroupRequest.Subscribe(Some group)) when group = target -> Some id
                        | _ -> None)

                let reopen state =
                    state
                    |> ClientGroups.openGroup target
                    |> fst
                    |> ClientState.prepareSubscriptions

                Expect.isEmpty (reopen waiting |> snd) "opening while the request is pending does not duplicate it"

                let failed =
                    note
                        (ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = ProblemCode.Unavailable
                                text = "Failed"
                            })
                        waiting

                Expect.isEmpty (ClientState.prepareSubscriptions failed |> snd) "failure does not start a retry loop"
                let next, retry = reopen failed

                match retry with
                | [ Request.Group(fresh, GroupRequest.Subscribe(Some group)) as request ] ->
                    Expect.equal group target "the original Group is retried"
                    Expect.notEqual fresh id "retry has a new receipt owner"
                    Expect.equal next.pending[fresh].request request "retry owns the new request before transmission"
                | _ -> failtestf "Expected one Group retry, got %O" retry

            testCase "a focused Group suppresses attention for its Session members"
            <| fun () ->
                let member_ = agent "worker" SessionRunState.Running
                let otherMember = memberFixture "reader"
                let snapshot = group [ otherMember; member_ ]

                let emit sid =
                    let idle = session sid

                    let running =
                        { idle with
                            state = SessionRunState.Running
                            stepping = true
                        }

                    let waiting =
                        { idle with
                            state = SessionRunState.Waiting
                            question = Some(approval "permission")
                        }

                    let viewing =
                        baseState ()
                        |> note (ServerFrame.Event(HostEvent.Session running))
                        |> enter snapshot
                        |> fst
                        |> subscribe snapshot
                        |> fst

                    Expect.equal viewing.active (ActiveSurface.Group snapshot.group_id) "the Group is on screen"

                    let blurred, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.TerminalFocusChanged false)
                            (ClientTransition.update 5000L ClientEvent.Tick viewing |> fst)

                    let attention next state =
                        receive (ServerFrame.Event(HostEvent.Session next)) state
                        |> snd
                        |> List.exists (function
                            | ClientEffect.NotifyAttention _ -> true
                            | _ -> false)

                    [ attention idle viewing; attention waiting viewing; attention idle blurred ]

                Expect.equal (emit member_.session_id) [ false; false; true ] "focus controls member notifications"
                Expect.equal (emit otherMember.session_id) [ false; false; true ] "focus gating applies across surfaces"

            testCase "Group browser opens on its list and replies keep the current control"
            <| fun () ->
                let snapshot = group [ memberFixture "me" ]
                let drawer, effects = act (ClientAction.OpenHubGroups) (baseState ())
                let id = groupRequest (GroupRequest.List(None, None)) effects
                let back = drawer.panel.Value.ControlKey "scroll"

                let list = PanelList.Hub.terminalKey

                let focus key (state: ClientSnapshot) =
                    { state with
                        interaction =
                            { state.interaction with
                                terminal =
                                    { state.interaction.terminal with
                                        FocusedKey = key
                                        FocusedRegion = FocusRegion.Panel.key
                                    }
                            }
                    }

                Expect.equal
                    drawer.focusOrigin.key
                    (Some(drawer.panel.Value.ControlKey(list)))
                    "initial empty list receives focus"

                for initial in [ drawer; focus back drawer ] do
                    let browser =
                        note
                            (ServerFrame.Reply(
                                id,
                                HostReply.Group(GroupReply.Listed([ GroupSummary.ofSnapshot snapshot ], None))
                            ))
                            initial

                    Expect.equal browser.focusOrigin initial.focusOrigin "first page preserves focus"

                    Expect.equal (browserIds browser) [ "group" ] "the complete index is loaded"
                    Expect.isFalse ((browser.groupView "group").IsSome) "the index does not populate group detail"

            testCase "a stale Group list cannot roll back a subscribed rename"
            <| fun () ->
                let original = { group [] with title = "Original" }
                let active, _ = enter original (baseState ())
                let hub, effects = act ClientAction.OpenHubGroups active
                let id = groupRequest (GroupRequest.List(None, None)) effects
                let renamed = { original with title = "Renamed" }
                let hub = note (ServerFrame.Event(HostEvent.GroupUpdated renamed)) hub

                let complete =
                    note
                        (ServerFrame.Reply(
                            id,
                            HostReply.Group(GroupReply.Listed([ GroupSummary.ofSnapshot original ], None))
                        ))
                        hub

                Expect.equal (complete.groupSummaries |> List.map _.title) [ "Renamed" ] "Hub keeps the new title"
                Expect.equal (complete.groupView original.group_id).Value.snapshot.title "Renamed" "detail agrees"

            testCase "Group deletion on Host A does not hide the same ID on Host B"
            <| fun () ->
                let g = { group [] with group_id = "g" }

                let host name =
                    note (
                        ServerFrame.Event(
                            HostEvent.Host
                                {
                                    instance = name

                                }
                        )
                    )

                let onA =
                    listed [ g ] (baseState () |> host "A")
                    |> note (ServerFrame.Event(HostEvent.GroupDeleted "g"))

                let offline, _ =
                    ClientTransition.update 0L (ClientEvent.Disconnected "Host A stopped") onA

                let onB, effects = ClientTransition.update 0L ClientEvent.Reconnected offline
                let id = groupRequest (GroupRequest.List(None, None)) effects

                let shown =
                    note
                        (ServerFrame.Reply(id, HostReply.Group(GroupReply.Listed([ GroupSummary.ofSnapshot g ], None))))
                        (host "B" onB)

                Expect.equal shown.host.Value.instance "B" "connected to a distinct host"
                Expect.equal (browserIds shown) [ "g" ] "new host owns its directory"

            testCase "Hub advances an empty Group search page and shows complete counts"
            <| fun () ->
                let summary =
                    group [ memberFixture "first"; memberFixture "second" ]
                    |> GroupSummary.ofSnapshot

                let drawer, effects = act ClientAction.OpenHubGroups (baseState ())
                let id = groupRequest (GroupRequest.List(None, None)) effects

                let partial, effects =
                    receive (ServerFrame.Reply(id, HostReply.Group(GroupReply.Listed([], Some "scan-boundary")))) drawer

                let next = groupRequest (GroupRequest.List(None, Some "scan-boundary")) effects

                let complete =
                    note (ServerFrame.Reply(next, HostReply.Group(GroupReply.Listed([ summary ], None)))) partial

                Expect.sequenceEqual (complete.groupSummaries |> List.map _.member_count) [ 2L ] "one complete row"
            testCase "idle Group Ctrl+C clears a draft and exits on an empty composer"
            <| fun () ->
                let group, _ =
                    enter (group [ memberFixture "me" ]) (baseState () |> composer "private draft")

                let cleared, effects =
                    group |> composer "Group draft" |> act ClientAction.HandleInterrupt

                Expect.isEmpty effects "clearing the draft does not exit or cancel"
                Expect.equal (ClientState.composerEditor cleared).Text "" "Ctrl+C clears the Group composer"

                Expect.equal
                    (cleared.interaction.editor (EditorKey.Message "private")).Text
                    "private draft"
                    "the other composer keeps its draft"

                let _, effects = act ClientAction.HandleInterrupt cleared
                Expect.contains effects ClientEffect.Quit "Ctrl+C on the idle empty Group requests exit"

            testCase "Group delete confirmation counts open worktree owners"
            <| fun () ->
                let member_ name state =
                    { memberFixture name with
                        worktree_id = Some name
                        workspace = GroupWorkspace.Worktree
                        state = Some state
                    }

                let snapshot =
                    group
                        [
                            member_ "open" SessionRunState.Idle
                            member_ "closed" SessionRunState.Closed
                            { member_ "borrower" SessionRunState.Idle with
                                workspace = GroupWorkspace.DirRo
                            }
                            memberFixture "no-worktree"
                        ]

                let stale =
                    { session "closed" with
                        workspace =
                            WorkspaceSnapshot.Worktree(
                                "/wt",
                                "closed",
                                "/repo",
                                "base",
                                SnapshotWorktreeState.Active,
                                None,
                                SnapshotAccess.ReadWrite
                            )
                    }

                let state = baseState ()

                let confirming =
                    manageGroup
                        snapshot
                        { state with
                            sessions = state.sessions.observe DetailSource.Read (stale)
                        }
                    |> manage GroupAction.ConfirmDelete

                let screen, _ = ClientPanelTestFixture.frame 200 40 ignore confirming

                Expect.stringContains
                    (screen.Split('\n') |> Array.map _.Trim() |> String.concat " ")
                    "1 member session(s) have active worktrees and will remain open after deleting the group."
                    "count excludes closed owners and ordinary sessions"
            testCase "Manage closes after confirmed local or remote group deletion"
            <| fun () ->
                let snapshot = group [ memberFixture "me" ]
                let managed = manageGroup snapshot (baseState ())
                let confirming = manage GroupAction.ConfirmDelete managed

                let deleting, effects = groupAction GroupAction.Save confirming

                Expect.stringContains
                    (ClientPanelTestFixture.frame 100 40 ignore deleting |> fst)
                    "Deleting group…"
                    "pending operation"

                let id = groupRequest (GroupRequest.Delete snapshot.group_id) effects

                let removed =
                    note (ServerFrame.Event(HostEvent.GroupDeleted snapshot.group_id)) deleting

                let completed =
                    note (ServerFrame.Reply(id, HostReply.Group(GroupReply.Deleted snapshot.group_id))) removed

                let remote, effects =
                    confirming
                    |> note (ServerFrame.Event(HostEvent.GroupDeleted snapshot.group_id))
                    |> groupAction GroupAction.Save

                Expect.isEmpty effects "already deleted Groups do not send another deletion"

                let replyOnly =
                    note (ServerFrame.Reply(id, HostReply.Group(GroupReply.Deleted snapshot.group_id))) deleting

                for result in [ completed; remote; replyOnly ] do
                    Expect.isNone result.panel "the editor is closed"

                    Expect.equal
                        result.active
                        (ActiveSurface.Session "private")
                        "deletion returns to the private Session"

                    Expect.isFalse ((result.groupView snapshot.group_id).IsSome) "the group is evicted"
                    Expect.isEmpty result.coveredPanels "the dead Manage page is removed"

            testCase "Group copies use the Group for clipboard status and errors"
            <| fun () ->
                let snapshot = group [ memberFixture "me"; agent "reviewer" SessionRunState.Idle ]
                let opened, _ = enter snapshot (baseState ())
                let groupView = opened.activeGroup.Value
                let message = post snapshot 1L (Some "session-reviewer") "reviewer" "copied reply"
                let reader = opened.interaction.reader opened.readerKey

                let reader =
                    ClientGroups.entries
                        { groupView with
                            messages = Map.ofList [ message.seq, message ]
                        }
                    |> reader.SetEntries

                let opened =
                    { opened with
                        interaction =
                            { opened.interaction with
                                readers = Map.ofList [ opened.readerKey, reader ]
                            }
                    }

                let _, latest = act ClientAction.CopyLatest opened
                Expect.contains latest (ClientEffect.Copy("group", "copied reply")) "latest reply targets the group"

                let selected = (TextEditor "composer selection").SelectAll()

                let opened =
                    apply (ClientAction.SetEditor(ClientState.composerKey opened, selected)) opened

                let _, copy = act ClientAction.CopyComposerSelection opened
                Expect.contains copy (ClientEffect.Copy("group", "composer selection")) "editor copy targets the group"

                let advance event = ClientTransition.update 0L event >> fst
                let copying = advance (ClientEvent.Act(ClientAction.Copy "copied text")) opened
                let operation = copying.interaction.clipboardPending.Value.operation
                Expect.equal copying.notice (Some "Copying...") "Group shows clipboard progress"

                let copied =
                    advance (ClientEvent.ClipboardFinished(operation, "group", Ok ClipboardDelivery.Native)) copying

                Expect.equal copied.notice (Some "Copied.") "Group shows clipboard success"

                let failed =
                    advance (ClientEvent.ClipboardFinished(operation, "group", Error "Clipboard failed.")) copying

                Expect.equal failed.notice (Some "Clipboard failed.") "Group shows clipboard failure"

                Expect.isTrue
                    (failed.feedback.conditions.ContainsKey(FeedbackOwner.Local("group", ClientOperation.Copy)))
                    "failure belongs to the originating Group"

                Expect.isFalse
                    (failed.feedback.conditions.ContainsKey(FeedbackOwner.Local("private", ClientOperation.Copy)))
                    "private Session has no clipboard failure"

            testCase "Group transcript shows posting, history retry, and work before streaming"
            <| fun () ->
                let snapshot =
                    { group [ agent "alice" SessionRunState.Running ] with
                        latest_seq = 1L
                    }

                let opened, effects = enter snapshot (baseState ())

                let screen state =
                    ClientPanelTestFixture.frame 100 36 ignore state |> fst

                let request = GroupRequest.History("group", Some 0L)
                let historyId = groupRequest request effects
                Expect.stringContains (screen opened) "Loading group messages…" "history in flight"
                let failed = refusal historyId "group page failed" opened
                Expect.stringContains (screen failed) "Group history unavailable. group page failed" "failed page"

                Expect.contains
                    (ClientPanelTestFixture.clickActions 100 "group.retry-history" failed)
                    (ClientAction.RetryGroupHistory "group")
                    "retry is clickable"

                let retry, effects = act (ClientAction.RetryGroupHistory "group") failed
                let retryId = groupRequest request effects

                let retry, effects = act (ClientAction.RetryGroupHistory "group") retry
                Expect.isEmpty (sends effects) "retry keeps one page in flight"

                let retry =
                    note (history "group" [ post snapshot 1L None "me" "late page" ] None historyId) retry

                Expect.isTrue (retry.pending.ContainsKey retryId) "the stale reply cannot settle the retry"
                Expect.equal (retry.groupView "group").Value.syncedThrough 0L "the stale page does not advance coverage"

                let other = { snapshot with group_id = "other" }

                let unmatched =
                    note (history "other" [ post other 1L None "me" "wrong group" ] None retryId) retry

                Expect.isFalse (ClientGroups.historyPending "group" unmatched) "wrong-group reply fails the request"

                Expect.equal
                    (unmatched.groupView "group").Value.syncedThrough
                    0L
                    "wrong-group page does not advance coverage"

                Expect.isNone (unmatched.groupView "other") "wrong-group page creates no view"

                let loaded =
                    note (history "group" [ post snapshot 1L None "me" "before" ] None retryId) retry

                Expect.isFalse ((screen loaded).Contains "Loading group messages…") "history settled"
                Expect.stringContains (screen loaded) "Working…" "active member before a reply commits"

                let _, escape = act ClientAction.Escape loaded
                Expect.isEmpty (sends escape) "Escape never sends group-wide cancellation"

                let submitted, effects =
                    loaded |> composer "hello" |> act ClientAction.ComposerEnter

                let id =
                    groupRequest (GroupRequest.Post("group", "hello", GroupDispatch.All)) effects

                Expect.stringContains (screen submitted) "Sending…" "post in flight"

                let posted = post snapshot 2L None "me" "hello"

                let confirmed =
                    note (ServerFrame.Reply(id, HostReply.Group(receipt posted))) submitted

                for settled in [ confirmed; refusal id "post refused" submitted ] do
                    Expect.isFalse ((screen settled).Contains "Sending…") "post settled"

                let completed =
                    post snapshot 3L (Some "session-alice") "alice" "committed reply" |> live

                let echoed = note (live posted) confirmed

                Expect.equal
                    (echoed.groupView "group").Value.syncedThrough
                    2L
                    "the broadcast advances coverage past the receipt"

                let updated = note completed echoed
                Expect.equal (updated.groupView "group").Value.syncedThrough 3L "the next broadcast advances coverage"
                Expect.stringContains (screen updated) "committed reply" "timeline shows the committed reply"

            testCase "a refused Group post preserves newer typing and recovers the original"
            <| fun () ->
                let opened, _ = enter (group [ memberFixture "me" ]) (baseState ())

                let submitted, effects =
                    opened |> composer "original" |> act ClientAction.ComposerEnter

                let id =
                    groupRequest (GroupRequest.Post("group", "original", Galatea.Protocol.GroupDispatch.All)) effects

                let refused = submitted |> composer "newer draft" |> refusal id "Post refused."
                Expect.equal (ClientState.composerEditor refused).Text "newer draft" "new typing survives"
                let recoveryId, recovered = List.exactlyOne refused.recoveredDrafts

                Expect.equal
                    (recoveryId, recovered.surface, recovered.editor.Text, recovered.admission)
                    (id, ActiveSurface.Group "group", "original", AdmissionState.Refused)
                    "recovery is scoped to the group"

                for action in [ ClientAction.ComposerDelete; ClientAction.HandleInterrupt ] do
                    let alerts, effects = refused |> composer "" |> act action
                    Expect.isFalse (List.contains ClientEffect.Quit effects) "empty composer protects the recovery"
                    Expect.equal (alerts.panel |> Option.map _.name) (Some PanelKind.Notice) "exit opens Alerts"
                    let _, effects = act (ClientAction.CopyRecovered id) alerts
                    Expect.contains effects (ClientEffect.Copy("group", "original")) "recovered post can be copied"
                    let restored = apply (ClientAction.RestoreRecovered id) alerts
                    Expect.equal (ClientState.composerEditor restored).Text "original" "restore the original editor"
                    Expect.isEmpty restored.recoveredDrafts "restored draft no longer needs recovery"

            for explicitWake in [ false; true ] do
                let delivery = if explicitWake then "Auto" else "NoteOnly"

                testCase $"an unconfirmed {delivery} post keeps its ID, content and delivery after reconnect"
                <| fun () ->
                    let worker = agent "worker" SessionRunState.Idle

                    let snapshot =
                        { group [ worker ] with
                            title = "Discussion"
                        }

                    let opened, _ = enter snapshot (baseState ())

                    let intent =
                        if explicitWake then
                            GroupDispatch.Handles [ "worker" ]
                        else
                            Galatea.Protocol.GroupDispatch.NoteOnly

                    let submitted, effects =
                        opened
                        |> composer "original @worker"
                        |> act (
                            if explicitWake then
                                ClientAction.ComposerEnter
                            else
                                ClientAction.PostGroupNote
                        )

                    let operation = GroupRequest.Post("group", "original @worker", intent)

                    let id = groupRequest operation effects
                    let original = Request.Group(id, operation)

                    for wrong in
                        [
                            ServerFrame.Reply(id, HostReply.Renamed("session"))
                            ServerFrame.Reply(
                                id,
                                HostReply.Group(receipt (post snapshot 1L (Some "worker") "worker" "original @worker"))
                            )
                            ServerFrame.Reply(id, HostReply.Group(receipt (post snapshot 1L None "me" "different")))
                        ] do
                        let unknown = note wrong submitted

                        Expect.isTrue
                            (ClientState.admissionUnknown id unknown)
                            "invalid receipt leaves post unconfirmed"

                        Expect.equal
                            (sends (snd (act (ClientAction.RetryPending id) unknown)))
                            [ original ]
                            "same post ID and dispatch"

                        Expect.isEmpty unknown.recoveredDrafts "post was not refused"

                    let disconnected, _ =
                        submitted
                        |> composer "newer draft"
                        |> ClientTransition.update 0L (ClientEvent.Disconnected "went offline")

                    Expect.isTrue (ClientGroups.canContinue opened opened.activeGroup.Value) "idle group can continue"

                    Expect.isTrue
                        (ClientGroups.canContinue submitted submitted.activeGroup.Value)
                        "Continue remains available in a live Group"

                    groupRequest (GroupRequest.Continue "group") (snd (act ClientAction.GroupContinue submitted))
                    |> ignore

                    Expect.equal disconnected.pending[id].request original "request stayed frozen"
                    Expect.isEmpty disconnected.recoveredDrafts "unknown delivery does not restore a draft"
                    Expect.equal (ClientState.composerEditor disconnected).Text "newer draft" "new typing survives"
                    let alerts, _ = disconnected |> composer "" |> act ClientAction.ComposerDelete
                    Expect.equal (alerts.panel |> Option.map _.name) (Some PanelKind.Notice) "exit opens Alerts"

                    let reconnected, _ = ClientTransition.update 0L ClientEvent.Reconnected disconnected

                    let suggestions =
                        OmniPalette.completion
                            { OmniPaletteState.create () with
                                editor = TextEditor "retry"
                            }
                            reconnected
                        |> CommandCompletion.matches
                        |> List.map _.action

                    Expect.contains suggestions (ClientAction.RetryPending id) "Omni offers a retry in the group"
                    let _, effects = act (ClientAction.RetryPending id) reconnected
                    Expect.equal effects [ ClientEffect.Send original ] "retry sends the same ID, delivery and text"

                    let accepted =
                        reconnected
                        |> note (
                            ServerFrame.Reply(
                                id,
                                HostReply.Group(receipt (post snapshot 1L None "me" "original @worker"))
                            )
                        )

                    Expect.isFalse (accepted.pending.ContainsKey id) "receipt settles the pending post"
                    Expect.isFalse (accepted.drafts.ContainsKey id) "receipt retires its submitted draft"

                    let refused = refusal id "Post refused." reconnected

                    Expect.equal
                        (List.exactlyOne refused.recoveredDrafts |> snd).editor.Text
                        "original @worker"
                        "confirmed refusal recovers the draft"

            testCase "group deletion recovers an unconfirmed post in Alerts"
            <| fun () ->
                let snapshot = group [ memberFixture "me" ]
                let opened, _ = enter snapshot (baseState ())

                let sending, effects =
                    opened |> composer "Waiting for admission" |> act ClientAction.ComposerEnter

                let id =
                    groupRequest
                        (GroupRequest.Post("group", "Waiting for admission", Galatea.Protocol.GroupDispatch.All))
                        effects

                let disconnected, _ =
                    ClientTransition.update 0L (ClientEvent.Disconnected "offline") sending

                let reconnected, _ = ClientTransition.update 0L ClientEvent.Reconnected disconnected
                Expect.isTrue (ClientState.admissionUnknown id reconnected) "the post was unconfirmed before deletion"

                for pending in [ sending; reconnected ] do
                    let removed = note (ServerFrame.Event(HostEvent.GroupDeleted "group")) pending
                    Expect.isFalse (removed.pending.ContainsKey id) "the post can no longer be retried"

                    match removed.drafts.TryFind id with
                    | Some(PromptDraft.Recovered recovered) ->
                        Expect.equal recovered.surface (ActiveSurface.Group "group") "the draft keeps its source group"
                        Expect.equal recovered.editor.Text "Waiting for admission" "the submitted text is preserved"
                        Expect.equal recovered.admission AdmissionState.Unknown "deletion leaves admission unknown"
                    | other -> failtestf "Expected a recovered draft, got %O" other

                    let alerts = apply ClientAction.ComposerDelete removed
                    Expect.equal alerts.panel.Value.name PanelKind.Notice "exit opens Alerts to review the draft"

                    Expect.equal
                        alerts.notice
                        (Some "Recovered drafts remain. Review them before exiting, or use /quit.")
                        "exit reports the recovered draft"

            testCase "Group prompts do not inherit a private approval with the same ID"
            <| fun () ->
                let id = "task/shared"
                let privateApproval = approval id

                let privateSession =
                    { session "private" with
                        state = SessionRunState.Waiting
                        question = Some privateApproval
                    }

                let initial =
                    baseState ()
                    |> note (ServerFrame.Event(HostEvent.Session privateSession))
                    |> note (
                        ServerFrame.Event(
                            HostEvent.Task
                                {
                                    session = privateSession.session
                                    id = "shared"
                                    call_id = "same-id"
                                    name = "private tool"
                                    arguments = "{}"
                                    state = TaskRunState.Waiting
                                    facts = None
                                    started_at_ms = None
                                    summary =
                                        {
                                            action = "private tool"
                                            subject = None
                                            outcome = None
                                        }
                                }
                        )
                    )

                Expect.isSome (ClientState.userApprovalCall id initial) "fixture has a colliding call"

                Expect.isTrue (Question.isApproval (Some privateApproval) initial) "private question is an approval"

                let prompt = question id "Authorize this suggestion?" [ "Deny"; "Approve once" ]
                let opened, _ = enter (group [ waiting "reviewer" prompt ]) initial

                Expect.isFalse
                    (Question.isApproval (Some privateApproval) opened)
                    "the dock uses the active Group prompt even when the private approval shares its ID"

            testCase "incoming group questions stay in the footer until explicitly opened"
            <| fun () ->
                let alpha = waiting "alpha" (approval "shared")
                let beta = agent "beta" SessionRunState.Running
                let snapshot = group [ alpha; beta ]
                let opened, _ = enter snapshot (baseState ())
                let closed = apply ClientAction.Escape opened
                Expect.isNone closed.panel "Escape dismisses the dock"

                Expect.equal
                    (BottomChrome.supporting 100 closed).action
                    (Some FooterAction.Question)
                    "a group without humans still offers Answer question"

                let unchanged = note (ServerFrame.Event(HostEvent.GroupUpdated snapshot)) closed
                Expect.isNone unchanged.panel "existing questions stay dismissed"

                let beta = waiting "beta" (question "shared" "New question from beta" [])

                let incoming =
                    note
                        (ServerFrame.Event(
                            HostEvent.GroupUpdated
                                { snapshot with
                                    members = [ alpha; beta ]
                                }
                        ))
                        unchanged

                Expect.isNone incoming.panel "the incoming question does not open the dock"
                Expect.equal (QuestionActions.questions incoming |> List.length) 2 "both questions remain accessible"
                let selected = apply (ClientAction.OpenGroupQuestion beta.session_id) incoming

                Expect.equal
                    selected.groupQuestion
                    (Some(beta.session_id, "shared"))
                    "clicking a member opens its question"

                Expect.equal (selected.panel |> Option.map _.name) (Some PanelKind.Question) "the dock opens explicitly"

                let question =
                    QuestionActions.currentQuestion selected
                    |> Option.map (fun (_, _, question) -> question)

                Expect.equal question beta.question "the dock displays the selected member's question"

                let switched, _ = ClientPanelTestFixture.routeFocused "Left" selected

                Expect.equal
                    switched.groupQuestion
                    (Some(alpha.session_id, "shared"))
                    "Left switches from the text-only question"

            testCaseTask "a held Inspect Session cannot open a different waiting member"
            <| fun () ->
                task {
                    let alpha = waiting "alpha" (question "alpha" "Alpha question" [])
                    let bravo = waiting "bravo" (question "bravo" "Bravo question" [])

                    let mutable state =
                        enter (group [ alpha; bravo ]) (baseState ())
                        |> fst
                        |> apply (ClientAction.OpenGroupQuestion alpha.session_id)

                    let actions = System.Collections.Concurrent.ConcurrentQueue<ClientAction>()
                    let scope = state.panel.Value.scope

                    let handled =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let terminal = TestPresentation(100, 30)
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let token = deadline.Token

                    let inputs: TerminalClientView.FrameInputs =
                        {
                            columns = 100
                            lines = 30
                            palette = TerminalTheme.createForBackground None
                            pulse = 0
                            dispatch = actions.Enqueue


                            terminalLink = None
                            nextCompanionDisplay = fun display -> display.Next
                            nextCompanionCharacter = None
                            renderAvatar = None
                        }

                    let render () =
                        TerminalClientView.render inputs state
                        |> Ui.bind (fun bindings -> bindings.Bind("F12", fun () -> handled.SetResult()))

                    let app, running = startView terminal render token

                    let key sid =
                        PanelKeys.button PanelKind.Question (("detail:open-member-session:" + sid))

                    do!
                        withAsyncCleanup
                            (fun () ->
                                task {
                                    let! before =
                                        terminal.WaitForFrame(
                                            "Alpha’s visible control",
                                            _.ClippedBounds(key alpha.session_id),
                                            token
                                        )

                                    let press = sprintf "\u001b[<0;%d;%dM" (before.X + 1) (before.Y + 1)
                                    let release = sprintf "\u001b[<0;%d;%dm" (before.X + 1) (before.Y + 1)
                                    terminal.Push press
                                    do! terminal.WaitForFocusedMetric(key alpha.session_id, token)

                                    app.Post(fun () -> state <- apply (ClientAction.GroupQuestion 1) state)

                                    let! after =
                                        terminal.WaitForFrame(
                                            "Bravo’s control after switching question",
                                            (fun frame ->
                                                if frame.ScreenContains "@bravo" then
                                                    frame.ClippedBounds(key bravo.session_id)
                                                else
                                                    None),
                                            token
                                        )

                                    Expect.equal after before "the new Inspect Session occupies the held coordinates"

                                    terminal.Push(release + press + release + "\u001b[24~")
                                    do! handled.Task.WaitAsync token

                                    Expect.sequenceEqual
                                        actions
                                        [
                                            ClientAction.PanelGesture(
                                                scope,
                                                [ ClientAction.OpenGroupSession bravo.session_id ]
                                            )
                                        ]
                                        "only the fresh click dispatches"
                                })
                            (fun () -> stopView app running)
                }

            testCaseTask "a held Submit cannot send a different waiting member's draft"
            <| fun () ->
                task {
                    let alpha = waiting "alpha" (question "shared" "Alpha question" [])
                    let bravo = waiting "bravo" (question "shared" "Bravo question" [])

                    let mutable state =
                        enter
                            (group [ alpha; bravo ])
                            { baseState () with
                                connection = ConnectionState.Connected
                            }
                        |> fst
                        |> apply (ClientAction.OpenGroupQuestion alpha.session_id)
                        |> apply (ClientAction.AppendQuestionAnswer(alpha.session_id, "shared", "Alpha draft"))
                        |> apply (ClientAction.GroupQuestion 1)
                        |> apply (ClientAction.AppendQuestionAnswer(bravo.session_id, "shared", "Bravo draft"))
                        |> apply (ClientAction.GroupQuestion -1)

                    let requests = System.Collections.Concurrent.ConcurrentQueue<Request>()

                    let handled =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let terminal = TestPresentation(100, 30)
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let token = deadline.Token

                    let dispatch action =
                        let next, effects = act action state
                        state <- next
                        sends effects |> List.iter requests.Enqueue

                    let inputs: TerminalClientView.FrameInputs =
                        {
                            columns = 100
                            lines = 30
                            palette = TerminalTheme.createForBackground None
                            pulse = 0
                            dispatch = dispatch


                            terminalLink = None
                            nextCompanionDisplay = fun display -> display.Next
                            nextCompanionCharacter = None
                            renderAvatar = None
                        }

                    let render () =
                        TerminalClientView.render inputs state
                        |> Ui.bind (fun bindings -> bindings.Bind("F12", fun () -> handled.SetResult()))

                    let app, running = startView terminal render token

                    let key sid =
                        PanelKeys.button PanelKind.Question (("submit-answer:" + sid + ":" + "shared"))

                    do!
                        withAsyncCleanup
                            (fun () ->
                                task {
                                    let! before =
                                        terminal.WaitForFrame(
                                            "Alpha’s visible control",
                                            _.ClippedBounds(key alpha.session_id),
                                            token
                                        )

                                    let press = sprintf "\u001b[<0;%d;%dM" (before.X + 1) (before.Y + 1)
                                    let release = sprintf "\u001b[<0;%d;%dm" (before.X + 1) (before.Y + 1)
                                    terminal.Push press
                                    do! terminal.WaitForFocusedMetric(key alpha.session_id, token)

                                    app.Post(fun () -> dispatch (ClientAction.GroupQuestion 1))

                                    let! after =
                                        terminal.WaitForFrame(
                                            "Bravo’s control after switching question",
                                            (fun frame ->
                                                if frame.ScreenContains "Bravo draft" then
                                                    frame.ClippedBounds(key bravo.session_id)
                                                else
                                                    None),
                                            token
                                        )

                                    Expect.equal after before "the new Submit occupies the held coordinates"

                                    terminal.Push(release + "\u001b[24~")
                                    do! handled.Task.WaitAsync token
                                    Expect.isEmpty requests "the stale release sends no answer"

                                    terminal.Push(press + release)
                                    do! terminal.WaitFor("Submitting answer…", token)

                                    match requests.ToArray() with
                                    | [| Request.Answer(_, sid, "shared", "Bravo draft") |] ->
                                        Expect.equal sid bravo.session_id "a fresh click submits Bravo's saved draft"
                                    | actual -> failtestf "Expected one answer, got %O" actual
                                })
                            (fun () -> stopView app running)
                }

            testCase "deleted or refused Groups keep their drafts and notices after deleting the fallback Session"
            <| fun () ->
                let snapshot = group [ memberFixture "me" ]

                let initial =
                    baseState () |> note (ServerFrame.Event(HostEvent.Session(session "private")))

                let opened, _ = enter snapshot initial
                let drafted = composer "retained Group draft" opened

                let refused, _ =
                    ClientTransition.update
                        0L
                        (ClientEvent.Received(
                            ServerFrame.Problem(
                                {
                                    owner = ProblemOwner.Request "subscribe"
                                    code = ProblemCode.Refused
                                    text = "Group subscription refused."
                                }
                            )
                        ))
                        (ClientRequests.registerSubscription
                            (Request.Group("subscribe", GroupRequest.Subscribe(Some "group")))
                            drafted)

                let deleted = note (ServerFrame.Event(HostEvent.GroupDeleted "group")) drafted

                for fallback, expected in
                    [
                        deleted, "The group was deleted. Draft preserved in Alerts."
                        refused, "Group subscription refused."
                    ] do
                    Expect.equal fallback.active initial.active "eviction returns to the fallback Session"
                    Expect.stringContains fallback.notice.Value expected "eviction feedback appears on the fallback"

                    let after = note (ServerFrame.Event(HostEvent.SessionRemoved "private")) fallback

                    Expect.isFalse (after.sessions.entries.ContainsKey "private") "the unrelated Session was removed"
                    Expect.stringContains after.notice.Value expected "eviction feedback survives removal"

                    let details = ClientState.noticeDetails after

                    Expect.equal
                        (after.recoveredDrafts |> List.map (fun (_, draft) -> draft.editor.Text))
                        [ "retained Group draft" ]
                        "Alerts still contain the preserved text"

                    Expect.stringContains details expected "Alerts still explain the eviction"

            testCase "deleted Group alerts stay independent until each Group's last draft is restored"
            <| fun () ->
                let first = group [ memberFixture "me" ]
                let second = { first with group_id = "other-group" }
                let opened, _ = enter first (baseState ())

                let submitted, effects =
                    opened |> composer "refused post" |> act ClientAction.ComposerEnter

                let refusedId =
                    groupRequest
                        (GroupRequest.Post("group", "refused post", Galatea.Protocol.GroupDispatch.All))
                        effects

                let deleted =
                    submitted
                    |> composer "unsent post"
                    |> refusal refusedId "Post refused."
                    |> note (ServerFrame.Event(HostEvent.GroupDeleted first.group_id))

                let opened, _ = enter second deleted

                let deleted =
                    opened
                    |> composer "another post"
                    |> note (ServerFrame.Event(HostEvent.GroupDeleted second.group_id))

                let owner cid =
                    FeedbackOwner.Local(cid, ClientOperation.Recovery)

                let firstId =
                    deleted.recoveredDrafts
                    |> List.find (fun (_, draft) -> draft.editor.Text = "unsent post")
                    |> fst

                let copied =
                    deleted
                    |> apply (ClientAction.Copy "private text")
                    |> apply (ClientAction.CopyRecovered firstId)

                for cid in [ first.group_id; second.group_id ] do
                    Expect.isNone copied.feedback.conditions[owner cid].target "each Alert is visible globally"

                let restored = copied |> apply (ClientAction.RestoreRecovered firstId)

                Expect.equal
                    (ClientState.composerEditor restored).Text
                    "unsent post"
                    "restores into the fallback Session"

                Expect.isTrue
                    (restored.feedback.conditions.ContainsKey(owner first.group_id))
                    "a draft still needs recovery"

                let restored =
                    restored |> composer "" |> apply (ClientAction.RestoreRecovered refusedId)

                Expect.equal (ClientState.composerEditor restored).Text "refused post" "the last draft was restored"

                Expect.isFalse
                    (restored.feedback.conditions.ContainsKey(owner first.group_id))
                    "the source Alert clears"

                Expect.isTrue
                    (restored.feedback.conditions.ContainsKey(owner second.group_id))
                    "the other Alert remains"

            testCase "deleting a Session releases staged attachments from pending, queued, and retained drafts"
            <| fun () ->
                let image name =
                    {
                        id = name
                        path = name + ".png"
                        label = name
                    }

                let withImages images =
                    ClientConversations.change "private" (fun view -> { view with attachments = images })

                let first, _ =
                    baseState ()
                    |> withImages [ image "pending" ]
                    |> ClientDrafts.beginMessage "private" "first" "first message" MessageOrigin.Composer

                let queued, effects =
                    first
                    |> withImages [ image "queued" ]
                    |> ClientDrafts.beginMessage "private" "queued" "queued message" MessageOrigin.Composer

                Expect.isEmpty effects "the queued message waits for the first admission"
                Expect.isFalse (queued.pending.ContainsKey "queued") "the queued draft has no pending request"
                Expect.hasLength (ClientState.conversation queued).queued 1 "the message is locally queued"

                let bound =
                    queued
                    |> withImages [ image "current" ]
                    |> note (
                        ServerFrame.Event(
                            HostEvent.Session
                                { session "session-id" with
                                    selector = "private"
                                }
                        )
                    )
                    |> ClientDrafts.retain
                        "rejected"
                        (ActiveSurface.Session "private")
                        (TextEditor "private")
                        [ image "retained" ]
                        AdmissionState.Refused
                    |> ClientDrafts.retain
                        "unrelated-draft"
                        (ActiveSurface.Group "group")
                        (TextEditor "unrelated-draft")
                        []
                        AdmissionState.Refused

                let removed, effects =
                    receive (ServerFrame.Event(HostEvent.SessionRemoved "session-id")) bound

                Expect.equal
                    (removed.drafts |> Map.keys |> Seq.toList)
                    [ "unrelated-draft" ]
                    "only the unrelated draft remains"

                let released =
                    effects
                    |> List.collect (function
                        | ClientEffect.ReleaseAttachments paths -> paths
                        | _ -> [])

                Expect.equal
                    (Set.ofList released)
                    (set [ "pending.png"; "queued.png"; "retained.png"; "current.png" ])
                    "release the evicted clipboard images"

                let projectReads =
                    sends effects
                    |> List.choose (function
                        | Request.Settings(_, SettingsRequest.Get(Some directory)) -> Some directory
                        | _ -> None)

                Expect.equal projectReads [ removed.workdir ] "the replacement draft resolves its launch directory once"

            testCase "Group post and answer errors outrank an older Session warning"
            <| fun () ->
                let alpha = waiting "alpha" (question "ask" "Which option?" [ "North" ])
                let beta = waiting "beta" (approval "review")
                let snapshot = group [ memberFixture "me"; alpha; beta ]
                let initial = baseState () |> apply (ClientAction.Notice "Older Session warning.")
                let opened, _ = enter snapshot initial
                Expect.equal opened.notice initial.notice "prior warning still exists"

                let check action text start =
                    let sending, effects = act action start
                    let id = sends effects |> List.exactlyOne |> Request.id
                    let refused = refusal id text sending
                    Expect.equal refused.notice (Some text) "the current Group failure is shown"

                    let condition = refused.feedback.conditions[refused.feedback.current.Value]
                    Expect.equal condition.target (Some "group") "feedback belongs to the active Group"

                check
                    ClientAction.ComposerEnter
                    "Group post failed."
                    (composer "first draft" (apply ClientAction.Escape opened))

                check (ClientAction.AnswerQuestion(alpha.session_id, "ask", "North")) "Group answer failed." opened

            testCase "Group commands cannot mutate the private Session and returning restores its composer"
            <| fun () ->
                let initial = baseState () |> composer "private draft"
                let snapshot = group [ memberFixture "me" ]
                let openGroup, _ = enter snapshot initial

                Expect.equal openGroup.active (ActiveSurface.Group "group") "Group is the active surface"
                Expect.equal openGroup.lastSession "private" "fallback Session is retained"
                Expect.equal (ClientState.composerKey openGroup) (EditorKey.GroupMessage "group") "Group editor key"
                Expect.equal openGroup.readerKey (ReaderKey.Group "group") "Group reader key"
                Expect.equal (ClientState.composerEditor openGroup).Text "" "private draft stays private"

                for action in
                    [
                        ClientAction.CompactContext None
                        ClientAction.ForkConversation
                        ClientAction.CyclePermissionMode
                        ClientAction.OpenPanel PanelKind.Rewind
                        ClientAction.OpenPanel PanelKind.Tools
                        ClientAction.InsertComposerText "!"
                    ] do
                    let refused, effects = act action openGroup
                    Expect.isEmpty effects "private action issues no effects"
                    Expect.equal refused.notice (Some "Available in a private session.") "clear refusal"

                let returned =
                    openGroup
                    |> apply (ClientAction.CompactContext None)
                    |> note (ServerFrame.Event(HostEvent.GroupDeleted "group"))

                Expect.isNone returned.notice "Group conditions stay in Alerts after returning to a private Session"

                Expect.stringContains
                    (ClientState.noticeDetails returned)
                    "Available in a private session."
                    "the condition remains recoverable"

                let palette = TerminalTheme.createForBackground None
                Expect.equal returned.active initial.active "deleted Group returns to last Session"
                Expect.equal (ClientState.composerEditor returned).Text "private draft" "draft survives"

                Expect.equal
                    (BottomChrome.supporting 100 returned)
                    (BottomChrome.supporting 100 initial)
                    "private footer unchanged"

                Expect.equal
                    (BottomChrome.horizonSpans palette 100 0 returned)
                    (BottomChrome.horizonSpans palette 100 0 initial)
                    "private Horizon unchanged"

                let ordinary = returned |> composer "" |> apply (ClientAction.TypeComposerText "@")
                Expect.isEmpty (ComposerTray.referenceMembers ordinary) "private completion never includes members"
                let search = ordinary.interaction.reference.Value.queryId

                let found, _ =
                    ClientTransition.update 0L (ClientEvent.PathsFound(search, [ "script.fs" ])) ordinary

                Expect.equal
                    (ComposerTray.referenceCandidates found)
                    [ "script.fs" ]
                    "private path completion keeps its order"

                let configuring = openGroup |> apply (ClientAction.OpenPanel PanelKind.Settings)
                Expect.equal configuring.active (ActiveSurface.Session "private") "Config targets the fallback"
                let cleared = openGroup |> apply (ClientAction.NewSession "new-private")
                Expect.equal cleared.active (ActiveSurface.Session "new-private") "Clear opens a new private draft"

            testCase "returning from a Group after reload resolves the same draft again"
            <| fun () ->
                let initial = baseState ()
                let workdir = initial.workdir

                let configured =
                    { initial with
                        conversationDefaults = Some SettingsFixtures.defaults
                        projectDefaults = Some(workdir, Error())
                    }

                let reloading, effects = act ClientAction.ReloadSettings configured

                let id =
                    sends effects
                    |> List.pick (function
                        | Request.Settings(id, SettingsRequest.Reload) -> Some id
                        | _ -> None)

                let grouped, _ = enter (group []) reloading

                let changed =
                    { SettingsFixtures.unconfigured with
                        version = "reloaded"
                    }

                let grouped, effects =
                    receive (ServerFrame.Reply(id, HostReply.Settings changed)) grouped

                Expect.isNone grouped.projectDefaults "the changed binding invalidates project defaults"
                Expect.isEmpty effects "remaining in a Group does not read project defaults"

                for returned, effects in
                    [
                        act (ClientAction.SelectSession initial.selected) grouped
                        act (ClientAction.OpenPanel PanelKind.Settings) grouped
                        receive (ServerFrame.Event(HostEvent.GroupDeleted "group")) grouped
                    ] do
                    Expect.equal returned.active initial.active "returns to the same draft"

                    let reads =
                        sends effects
                        |> List.choose (function
                            | Request.Settings(_, SettingsRequest.Get(Some directory)) -> Some directory
                            | _ -> None)

                    Expect.equal reads [ workdir ] "the active project is resolved once"
                    let _, effects = act (ClientAction.InsertComposerText "draft") returned
                    Expect.isEmpty (sends effects) "the in-flight project read is reused"

            testCase "history pages advance through sparse global sequences across a reconnect"
            <| fun () ->
                let snapshot =
                    { group [ memberFixture "me" ] with
                        latest_seq = 80L
                    }

                let opened, first = enter snapshot (baseState ())
                let firstId = groupRequest (GroupRequest.History("group", Some 0L)) first
                let subscribed, effects = subscribe snapshot opened
                Expect.isEmpty effects "subscribe does not duplicate an outstanding history request"

                let invalid, _ =
                    receive (history "group" [] (Some System.Int64.MaxValue) firstId) subscribed

                Expect.equal
                    (invalid.groupView "group").Value.syncedThrough
                    0L
                    "an empty page cannot jump past unread history"

                Expect.isFalse (invalid.pending.ContainsKey firstId) "invalid read completes with a protocol error"

                let buffered =
                    subscribed |> note (post snapshot 125L None "me" "live during catch-up" |> live)

                Expect.equal
                    (buffered.groupView "group").Value.syncedThrough
                    0L
                    "live does not jump over unread history"

                let next, effects =
                    receive
                        (history
                            "group"
                            [ post snapshot 5L None "me" "first"; post snapshot 24L None "me" "second" ]
                            (Some 24L)
                            firstId)
                        buffered

                let secondId = groupRequest (GroupRequest.History("group", Some 24L)) effects

                let next, effects =
                    receive
                        (history
                            "group"
                            [
                                post snapshot 80L None "me" "third"
                                post snapshot 125L None "me" "live during catch-up"
                            ]
                            None
                            secondId)
                        next

                Expect.isEmpty effects "stops at the observed high-water mark"

                Expect.equal
                    (Map.keys (next.groupView "group").Value.messages |> Seq.toList)
                    [ 5L; 24L; 80L; 125L ]
                    "merge and deduplication"

                let liveNext, effects =
                    receive (post snapshot 490L None "me" "valid sparse live event" |> live) next

                Expect.isEmpty effects "sparse live sequence does not fetch history"
                Expect.equal (liveNext.groupView "group").Value.syncedThrough 490L "live sequence advances coverage"

                let disconnected, _ =
                    ClientTransition.update 0L (ClientEvent.Disconnected "socket down") liveNext

                Expect.isNone disconnected.subscribedGroup "disconnect resets acknowledged subscription"
                let reconnected, _ = ClientTransition.update 0L ClientEvent.Reconnected disconnected
                let tracking, gap = subscribe { snapshot with latest_seq = 740L } reconnected
                let id = groupRequest (GroupRequest.History("group", Some 490L)) gap

                let current =
                    note (history "group" [ post snapshot 740L None "me" "missed while disconnected" ] None id) tracking

                Expect.equal (current.groupView "group").Value.syncedThrough 740L "reconnect repairs coverage"
                Expect.equal (current.interaction.reader current.readerKey).Entries.Length 6 "retains old messages"

            testCase "question switcher and scoped replies retain the Group across a private drill"
            <| fun () ->
                let alpha = waiting "alpha" (approval "one")
                let beta = waiting "beta" (question "two" "Which direction?" [ "North" ])
                let snapshot = group [ memberFixture "me"; alpha; beta ]
                let opened, _ = enter snapshot (baseState ())
                let opened, _ = subscribe snapshot opened

                let selected =
                    opened
                    |> apply (ClientAction.OpenGroupQuestion alpha.session_id)
                    |> apply (ClientAction.GroupQuestion 1)

                Expect.equal selected.groupQuestion (Some(beta.session_id, "two")) "switches member"

                let afterAnswer, effects =
                    act (ClientAction.AnswerQuestion(beta.session_id, "two", "North")) selected

                let id =
                    match sends effects with
                    | [ Request.Answer(id, sid, "two", "North") ] ->
                        Expect.equal sid beta.session_id "answers the member"
                        id
                    | actual -> failtestf "Unexpected answer effects %O" actual

                Expect.equal
                    afterAnswer.groupQuestion
                    (Some(beta.session_id, "two"))
                    "submission keeps the active question selected until it settles"

                let settled =
                    afterAnswer
                    |> note (
                        ServerFrame.Reply(id, HostReply.Accepted(AdmissionKind.Message, beta.session_id, "two", 1L))
                    )

                let withHistory =
                    (settled, [ 1L .. 18L ])
                    ||> List.fold (fun state i ->
                        note (post snapshot (i * 3L) None "me" ("line " + string<int64> i) |> live) state)

                let reader =
                    (withHistory.interaction.reader withHistory.readerKey).Layout(60, 4).Scroll(-9)

                let scrolled =
                    withHistory
                    |> ClientTransition.commitPreparedReaders (Map.ofList [ withHistory.readerKey, reader ])

                let privateView = scrolled |> apply (ClientAction.OpenGroupSession alpha.session_id)

                Expect.equal privateView.active (ActiveSurface.Session alpha.session_id) "opens member Session"

                Expect.equal
                    (ClientState.desiredSubscription privateView)
                    (Some alpha.session_id)
                    "subscribes to private records"

                Expect.equal (ClientState.desiredGroupSubscription privateView) (Some "group") "keeps Group subscribed"

                Expect.equal
                    privateView.groupReturn.Value.bookmark
                    (reader.Bookmark())
                    "stores exact transcript bookmark"

                let keptLive =
                    privateView
                    |> note (post snapshot 700L None "me" "while in private Session" |> live)

                let returned = keptLive |> apply ClientAction.ReturnToGroupOrParent
                let restored = (returned.interaction.reader returned.readerKey).Layout(60, 4)
                Expect.equal (restored.Bookmark()) (reader.Bookmark()) "restores the scrolled position"
                Expect.equal restored.Entries.Length 19 "Group continued receiving commits"
                let unrelated = privateView |> apply (ClientAction.SelectSession "unrelated")
                Expect.isNone unrelated.groupReturn "unrelated Session clears return link"
                Expect.isNone (ClientState.desiredGroupSubscription unrelated) "retires Group subscription"

            testCase "send note is one-shot and a refused post restores the draft"
            <| fun () ->
                let reviewer = agent "reviewer" SessionRunState.Idle
                let snapshot = group [ reviewer ]
                let opened, _ = enter snapshot (baseState ())

                let intent = GroupDispatch.Handles [ "reviewer" ]

                let _, effects =
                    opened |> composer "@reviewer please check" |> act ClientAction.ComposerEnter

                groupRequest (GroupRequest.Post("group", "@reviewer please check", intent)) effects
                |> ignore

                let invalid =
                    { snapshot with
                        members = [ { reviewer with muted = true } ]
                    }

                let updated = opened |> note (ServerFrame.Event(HostEvent.GroupUpdated invalid))

                let failed, effects =
                    updated |> composer "@reviewer please check" |> act ClientAction.ComposerEnter

                Expect.isEmpty (sends effects) "muted target refused"
                Expect.equal (ClientState.composerEditor failed).Text "@reviewer please check" "refused draft preserved"

                let sent, effects = act ClientAction.PostGroupNote failed

                groupRequest
                    (GroupRequest.Post("group", "@reviewer please check", Galatea.Protocol.GroupDispatch.NoteOnly))
                    effects
                |> ignore

                let noteId =
                    groupRequest
                        (GroupRequest.Post("group", "@reviewer please check", Galatea.Protocol.GroupDispatch.NoteOnly))
                        effects

                let failed = refusal noteId "Note refused." sent
                let _, effects = act ClientAction.ComposerEnter failed
                Expect.isEmpty (sends effects) "a refused note does not enable normal sends to muted members"

                let refused, effects =
                    opened |> composer (String.replicate 5000 "😀") |> act ClientAction.ComposerEnter

                Expect.isEmpty (sends effects) "UTF-8 byte limit is checked"
                Expect.stringContains refused.notice.Value "16 KiB" "byte limit appears in feedback"

            testCase "manage replies seed the current server fields and let the title change back"
            <| fun () ->
                let snapshot = group [ memberFixture "me" ]

                let found =
                    { snapshot with
                        title = "A"
                        archived = true
                    }

                let opened, _ = enter found (baseState ())
                let detail, effects = groupAction (GroupAction.Manage "group") opened
                Expect.isEmpty (sends effects) "the editor opens from the active group"

                let checkForm current (state: ClientSnapshot) =
                    let panel = state.panel.Value

                    Expect.equal
                        (match panel.state with
                         | PanelPage.GroupEditor(GroupDetail.Edit model) ->
                             PanelPage.GroupEditor(GroupDetail.Edit { model with fields = Map.empty })
                         | page -> page)
                        (PanelPage.GroupEditor(
                            GroupDetail.Edit(
                                GroupEditorModel.Empty(GroupEditorMode.Manage(GroupManagement.Create current))
                            )
                        ))
                        "server snapshot is baseline"

                    Expect.isNone (PanelRouter.activeRequest state panel) "request completed"

                    Expect.equal
                        (GroupForms.groupValues panel)
                        (current.title, current.archived)
                        "server values seed every field"

                    let unchanged, work = groupAction GroupAction.Save state
                    Expect.isEmpty work "unchanged form does not send an update"

                    Expect.equal
                        unchanged.panel.Value.notice
                        (Some(PanelNotice.Info "No changes to save."))
                        "save acknowledges the unchanged form"

                checkForm found detail

                let offline, _ =
                    groupAction
                        (GroupAction.PickExisting None)
                        { detail with
                            connection = ConnectionState.Disconnected
                        }

                let screen, _ = ClientPanelTestFixture.frame 100 40 ignore offline
                Expect.stringContains screen "Reconnect to load sessions." "offline candidate list"
                Expect.isFalse (screen.Contains "No open root sessions") "unknown candidates are not empty"

                let editing, effects =
                    detail
                    |> groupField (GroupField.Group GroupHeaderField.Title) "B"
                    |> groupAction GroupAction.Save

                let id =
                    groupRequest
                        (GroupRequest.Edit(
                            "group",
                            {
                                title = Some "B"
                                coordinator = GroupCoordinatorChange.Keep
                                archived = None
                                additions = []
                                members = []
                            }
                        ))
                        effects

                Expect.stringContains
                    (ClientPanelTestFixture.frame 100 40 ignore editing |> fst)
                    "Saving group…"
                    "pending operation"

                let updated = { found with title = "B" }

                let saved =
                    editing
                    |> note (ServerFrame.Event(HostEvent.GroupUpdated updated))
                    |> note (ServerFrame.Reply(id, HostReply.Group(GroupReply.Saved updated.group_id)))

                checkForm updated saved

                let _, effects =
                    saved
                    |> groupField (GroupField.Group GroupHeaderField.Title) "A"
                    |> groupAction GroupAction.Save

                groupRequest
                    (GroupRequest.Edit(
                        "group",
                        {
                            title = Some "A"
                            coordinator = GroupCoordinatorChange.Keep
                            archived = None
                            additions = []
                            members = []
                        }
                    ))
                    effects
                |> ignore

            testCase "a create reply adds the Group to the list after Escape"
            <| fun () ->
                let snapshot = group [ memberFixture "me" ]

                let saving, effects =
                    listed [ snapshot ] (baseState ())
                    |> manage (GroupAction.CreateGroup)
                    |> groupField (GroupField.Group GroupHeaderField.Title) "In flight"
                    |> groupAction GroupAction.Save

                Expect.stringContains
                    (ClientPanelTestFixture.frame 100 40 ignore saving |> fst)
                    "Saving group…"
                    "pending operation"

                let id = groupRequest (GroupRequest.Create("In flight", [])) effects

                let browser = apply ClientAction.Escape saving
                Expect.equal (browserIds browser) [ "group" ] "Escape returns to the existing browser"

                let created =
                    { snapshot with
                        group_id = "created"
                        title = "In flight"
                    }

                let refreshing, effects =
                    receive (ServerFrame.Reply(id, HostReply.Group(GroupReply.Saved created.group_id))) browser

                let listId = groupRequest (GroupRequest.List(None, None)) effects

                let updated =
                    note
                        (ServerFrame.Reply(
                            listId,
                            HostReply.Group(
                                GroupReply.Listed(List.map GroupSummary.ofSnapshot [ created; snapshot ], None)
                            )
                        ))
                        refreshing

                Expect.equal
                    (browserIds updated)
                    [ "created"; "group" ]
                    "the refreshed directory includes the saved group"

                Expect.equal updated.panel.Value.scope browser.panel.Value.scope "reply keeps the browser open"

            testCase "an edit refusal preserves the complete form"
            <| fun () ->
                let reviewer = agent "reviewer" SessionRunState.Idle
                let snapshot = group [ reviewer ]

                let editing, effects =
                    manageGroup snapshot (baseState ())
                    |> groupField (GroupField.Group GroupHeaderField.Title) "New title"
                    |> manage (GroupAction.ToggleMuted reviewer.session_id)
                    |> groupAction GroupAction.Save

                let id =
                    match sends effects with
                    | [ Request.Group(id, GroupRequest.Edit("group", changes)) ] ->
                        Expect.equal changes.title (Some "New title") "only changed title sent"

                        Expect.equal
                            changes.members
                            [ GroupMemberEdit.SetMuted(reviewer.session_id, true) ]
                            "staged mute sent"

                        id
                    | requests -> failtestf "Expected one edit, got %O" requests

                let refused = refusal id "Finish the active exchange." editing
                let _, effects = groupAction GroupAction.Save refused

                groupRequest
                    (GroupRequest.Edit(
                        "group",
                        {
                            title = Some "New title"
                            coordinator = GroupCoordinatorChange.Keep
                            archived = None
                            additions = []
                            members = [ GroupMemberEdit.SetMuted(reviewer.session_id, true) ]
                        }
                    ))
                    effects
                |> ignore

            testCase "a grouped Session keeps its draft and returns to its Group; removal restores private sends"
            <| fun () ->
                let standalone =
                    { session "private" with
                        selector = "private"
                    }

                let memberSession =
                    { standalone with
                        group_id = Some "group"
                    }

                let viewing =
                    baseState ()
                    |> note (ServerFrame.Event(HostEvent.Session memberSession))
                    |> composer "retained"

                Expect.isNone
                    (CommandRegistry.reason viewing (ClientAction.OpenPanel PanelKind.Close))
                    "/close available in open member Session"

                let closed =
                    note
                        (ServerFrame.Event(
                            HostEvent.Session
                                { memberSession with
                                    state = SessionRunState.Closed
                                }
                        ))
                        viewing

                Expect.isSome
                    (CommandRegistry.reason closed (ClientAction.OpenPanel PanelKind.Close))
                    "closed member cannot close again"

                let btw = ClientAction.AskSideQuestion "private?"

                Expect.equal
                    (CommandRegistry.reason viewing btw)
                    (Some "This Session belongs to a Group; post in the Group instead.")
                    "disabled command"

                let _, asked = act btw viewing
                Expect.isEmpty (sends asked) "no private side question"
                let blocked, effects = act ClientAction.ComposerEnter viewing
                Expect.isEmpty (sends effects) "member composer refuses private chat"
                Expect.equal (ClientState.composerEditor blocked).Text "retained" "draft retained"
                let back, _ = act ClientAction.ReturnToGroupOrParent blocked

                Expect.equal
                    back.panel.Value.state
                    (PanelPage.GroupEditor(GroupDetail.Loading "group"))
                    "open Group from membership"

                let resumed = blocked |> note (ServerFrame.Event(HostEvent.Session standalone))
                let _, effects = act ClientAction.ComposerEnter resumed

                Expect.exists
                    (sends effects)
                    (function
                    | Request.Message m -> m.text = "retained"
                    | _ -> false)
                    "standalone chat resumes"

            testCase "coordinator defaults stay explicit across mute and close"
            <| fun () ->
                let lead =
                    { agent "lead" SessionRunState.Idle with
                        is_coordinator = true
                    }

                let snapshot = group [ lead; agent "peer" SessionRunState.Idle ]
                let opened, _ = enter snapshot (baseState ())
                let draft = opened |> composer "start"
                let _, effects = act ClientAction.ComposerEnter draft

                groupRequest (GroupRequest.Post("group", "start", GroupDispatch.Coordinator)) effects
                |> ignore

                for unavailable in
                    [
                        { lead with muted = true }
                        { lead with
                            state = Some SessionRunState.Closed
                        }
                    ] do
                    let updated =
                        draft
                        |> note (
                            ServerFrame.Event(
                                HostEvent.GroupUpdated
                                    { snapshot with
                                        members = unavailable :: snapshot.members.Tail
                                    }
                            )
                        )

                    let blocked, effects = act ClientAction.ComposerEnter updated
                    Expect.isEmpty (sends effects) "default cannot expand to other members"
                    Expect.equal (ClientState.composerEditor blocked).Text "start" "draft preserved"
                    let noteOnly, _ = act ClientAction.ToggleGroupNote blocked
                    let _, effects = act ClientAction.ComposerEnter noteOnly

                    groupRequest (GroupRequest.Post("group", "start", GroupDispatch.NoteOnly)) effects
                    |> ignore

            testCase "a new Group opens a blank editor"
            <| fun () ->
                let editing = listed [] (baseState ()) |> manage GroupAction.CreateGroup
                let panel = editing.panel.Value
                Expect.equal (GroupForms.groupValues panel) ("", false) "blank Group"

                match panel.state with
                | PanelPage.GroupEditor(GroupDetail.Edit model) -> Expect.isEmpty model.drafts "no preset members"
                | other -> failtestf "Expected editor, got %O" other

            testCase "a late group subscription cannot restore a deleted group"
            <| fun () ->
                let snapshot = group [ memberFixture "me" ]

                let loading =
                    listed [ snapshot ] (baseState ())
                    |> manage (GroupAction.Open snapshot.group_id)

                let removed =
                    note (ServerFrame.Event(HostEvent.GroupDeleted snapshot.group_id)) loading

                let late, _ = subscribe snapshot removed
                Expect.isFalse ((late.groupView snapshot.group_id).IsSome) "the group stays deleted"
                Expect.isEmpty (browserIds late) "the summary stays deleted"

            testCase "group deletion and reconnect refusal retire only the group's answers and drafts"
            <| fun () ->
                let worker = waiting "shared" (question "q" "Which direction?" [ "North" ])
                let snapshot = group [ worker ]
                let opened, _ = enter snapshot (baseState ())

                let selected =
                    opened
                    |> apply (ClientAction.OpenGroupQuestion worker.session_id)
                    |> apply (ClientAction.SelectGroupAnswer(worker.session_id, "q", "North"))

                let submitted, effects =
                    act (ClientAction.AnswerQuestion(worker.session_id, "q", "north draft")) selected

                let answer =
                    match sends effects with
                    | [ Request.Answer(id, sid, "q", "north draft") ] when sid = worker.session_id -> id
                    | requests -> failtestf "Expected a Session answer, got %O" requests

                let other = EditorKey.GroupAnswer("other", worker.session_id, "q")
                let privateKey = EditorKey.PrivateAnswer(worker.session_id, worker.session_id, "q")

                let state =
                    submitted
                    |> ClientEditors.setText other "other group"
                    |> ClientEditors.setText privateKey "private"

                let verify state =
                    Expect.isFalse (state.pending.ContainsKey answer) "the group's answer submission is retired"

                    Expect.isTrue
                        (state.groupView "group"
                         |> Option.forall (fun view -> view.answerOptions.IsEmpty))
                        "the group's option is cleared"

                    Expect.isFalse
                        (state.interaction.editors.ContainsKey(EditorKey.GroupAnswer("group", worker.session_id, "q")))
                        "the group's answer text is cleared"

                    Expect.equal (ClientEditors.text other "" state) "other group" "another group keeps its draft"
                    Expect.equal (ClientEditors.text privateKey "" state) "private" "the private draft survives"
                    Expect.isNone state.groupQuestion "the Dock selection is cleared"

                verify (note (ServerFrame.Event(HostEvent.GroupDeleted "group")) state)

                let disconnected, _ =
                    ClientTransition.update 0L (ClientEvent.Disconnected "offline") state

                let ready, _ = ClientTransition.update 0L ClientEvent.Reconnected disconnected

                let denied, _ =
                    ClientTransition.update
                        0L
                        (ClientEvent.Received(
                            ServerFrame.Problem(
                                {
                                    owner = ProblemOwner.Request "sub"
                                    code = ProblemCode.Refused
                                    text = "Gone"
                                }
                            )
                        ))
                        (ClientRequests.registerSubscription
                            (Request.Group("sub", GroupRequest.Subscribe(Some "group")))
                            ready)

                verify denied

            testCase "a reconnect snapshot clears settled group answer refusals"
            <| fun () ->
                let worker = waiting "worker" (approval "review")
                let snapshot = group [ worker ]
                let opened, _ = enter snapshot (baseState ())
                let dock = apply (ClientAction.OpenGroupQuestion worker.session_id) opened

                let sending, effects =
                    act (ClientAction.AnswerQuestion(worker.session_id, "review", "Deny")) dock

                let id = sends effects |> List.exactlyOne |> Request.id
                let refused = refusal id "Answer refused." sending
                let owner = ClientRequests.requestOwner sending.pending[id]
                Expect.isTrue (refused.feedback.conditions.ContainsKey owner) "the refusal is stored for the question"

                let disconnected, _ =
                    ClientTransition.update 0L (ClientEvent.Disconnected "offline") refused

                let reconnected, _ = ClientTransition.update 0L ClientEvent.Reconnected disconnected

                let settled, _ =
                    subscribe
                        { snapshot with
                            members = [ { worker with question = None } ]
                        }
                        reconnected

                Expect.isNone settled.panel "the settled approval Dock closes"
                Expect.isFalse (settled.feedback.conditions.ContainsKey owner) "the obsolete refusal is retired"

            testCase "a retried automatic post lets the host use the current group mode"
            <| fun () ->
                let original =
                    { group [ agent "worker" SessionRunState.Idle ] with
                        title = "Discussion"
                    }

                let opened, _ = enter original (baseState ())

                let sending, effects =
                    opened |> composer "Restored post" |> act ClientAction.ComposerEnter

                let id =
                    groupRequest
                        (GroupRequest.Post("group", "Restored post", Galatea.Protocol.GroupDispatch.All))
                        effects

                let refused = refusal id "Group busy." sending

                let current =
                    note (ServerFrame.Event(HostEvent.GroupUpdated { original with title = "Updated" })) refused

                let _, retry = act ClientAction.ComposerEnter current

                groupRequest (GroupRequest.Post("group", "Restored post", Galatea.Protocol.GroupDispatch.All)) retry
                |> ignore

            testCase "a group workdir picker returns its path and focus to the opening draft"
            <| fun () ->
                let editing = manageGroup (group []) (baseState ()) |> manage GroupAction.Add
                let picker, effects = groupAction (GroupAction.ChooseDirectory 0) editing

                let id =
                    effects
                    |> List.pick (function
                        | ClientEffect.ReadPathPicker(id, _) -> Some id
                        | _ -> None)

                let field = GroupField.Member(0, GroupMemberField.Workdir)

                match picker.panel.Value.state with
                | PanelPage.PathPicker pathPicker ->
                    Expect.equal
                        pathPicker.destination
                        (PathPickerDestination.PanelField(editing.panel.Value.scope, FormField.Group field))
                        "the picker retains the exact opening panel and field"
                | _ -> failtest "Expected the path picker"

                let path = System.IO.Path.GetFullPath "/group/project"

                let returned, effects =
                    ClientTransition.update
                        0L
                        (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected path)))
                        picker

                Expect.equal returned.panel.Value.scope editing.panel.Value.scope "returns to the same Group Editor"

                Expect.equal
                    (GroupForms.read returned.panel.Value field)
                    path
                    "only the opening draft receives the path"

                Expect.equal
                    returned.focusOrigin.key
                    (Some(editing.panel.Value.ControlKey(PanelKeys.entry PanelKind.GroupEditor (FormField.Group field))))
                    "workdir regains focus"

                Expect.isEmpty effects "path selection does not save the group"

                let replacement =
                    picker
                    |> PanelRouter.map (fun panel ->
                        if panel.scope = editing.panel.Value.scope then
                            { panel with
                                scope = PanelId(picker.panelSequence + 1L)
                            }
                        else
                            panel)

                let rejected, effects =
                    ClientTransition.update
                        0L
                        (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected path)))
                        replacement

                match rejected.panel.Value.state with
                | PanelPage.PathPicker model ->
                    Expect.equal
                        model.notice
                        (Some "The original destination is no longer available.")
                        "new panel refused"
                | _ -> failtest "Expected the path picker to stay open"

                Expect.isEmpty effects "the replacement never receives the path"

            testCase "the Group Editor sends none as a literal reasoning effort tier"
            <| fun () ->
                let editing =
                    manageGroup (group []) (baseState ())
                    |> manage GroupAction.Add
                    |> groupField (GroupField.Member(0, GroupMemberField.Handle)) "reviewer"
                    |> groupField (GroupField.Member(0, GroupMemberField.Effort)) "none"

                let _, effects = groupAction GroupAction.Save editing

                match sends effects with
                | [ Request.Group(_,
                                  GroupRequest.Edit(_,
                                                    {
                                                        additions = [ GroupMemberSpec.InlineAgent spec ]
                                                    })) ] ->
                    Expect.equal spec.reasoning_effort (Galatea.Protocol.Change.Set "none") "explicit tier"
                | requests -> failtestf "Expected a group edit, got %O" requests

            testCase "a profile with a removed provider prefills the role prompt and the Group Editor saves"
            <| fun () ->
                let editing = manageGroup (group []) (baseState ()) |> manage GroupAction.Add

                let waiting, effects = groupAction (GroupAction.LoadProfiles 0) editing
                let id = sends effects |> List.exactlyOne |> Request.id

                let listed =
                    note (ServerFrame.Reply(id, HostReply.Profile(ProfileReply.Listed [ "reviewer" ]))) waiting

                let loading, effects =
                    groupAction (GroupAction.PrefillProfile(0, "reviewer")) listed

                let id = sends effects |> List.exactlyOne |> Request.id

                let profile =
                    {
                        name = "reviewer"
                        display_name = None
                        provider = Some "removed-provider"
                        model = Some "echo"
                        reasoning_effort = Some "high"
                        permission_mode = None
                        tools = None
                        raw_prompt = None
                        system_prompt = "Review carefully."
                    }

                let ready =
                    note (ServerFrame.Reply(id, HostReply.Profile(ProfileReply.Found profile))) loading

                Expect.equal
                    (GroupForms.read ready.panel.Value (GroupField.Member(0, GroupMemberField.RolePrompt)))
                    profile.system_prompt
                    "prompt is copied"

                Expect.equal ready.panel.Value.scope editing.panel.Value.scope "there is one sheet"

                let ready =
                    ready |> groupField (GroupField.Member(0, GroupMemberField.Handle)) "reviewer"

                let saving, effects = groupAction GroupAction.Save ready

                let id =
                    match sends effects with
                    | [ Request.Group(id,
                                      GroupRequest.Edit("group",
                                                        {
                                                            additions = [ GroupMemberSpec.InlineAgent spec ]
                                                        })) ] ->
                        Expect.equal spec.role_prompt (Some profile.system_prompt) "the save carries the visible prompt"
                        Expect.isNone spec.profile "the member is independent of the source profile"
                        Expect.isNone spec.provider "the member inherits its provider"
                        Expect.isNone spec.model "the member inherits its model"

                        Expect.equal
                            spec.reasoning_effort
                            Galatea.Protocol.Change.Keep
                            "the member inherits its reasoning effort"

                        id
                    | requests -> failtestf "Expected a group edit, got %O" requests

                let snapshot = group [ memberFixture "reviewer" ]

                let saved =
                    saving
                    |> note (ServerFrame.Event(HostEvent.GroupUpdated snapshot))
                    |> note (ServerFrame.Reply(id, HostReply.Group(GroupReply.Saved snapshot.group_id)))

                Expect.isNone (PanelRouter.activeRequest saved saved.panel.Value) "the save completes"
                Expect.isNone saved.panel.Value.notice "the editor has no save error"

                Expect.equal
                    (saved.groupView "group").Value.snapshot.members
                    snapshot.members
                    "the editor accepts the new member"

            testCase "the Group strip counts hidden members and pending questions at 80 by 24"
            <| fun () ->
                let members =
                    [
                        yield!
                            [ 1..8 ]
                            |> List.map (fun index -> agent (sprintf "reviewer-%02d" index) SessionRunState.Idle)
                        yield waiting "last" (approval "pending")
                    ]

                let opened, _ = enter (group members) (baseState ())
                let palette = TerminalTheme.createForBackground None
                let element = TranscriptPane.render palette ignore 0 false opened 80 24 id

                let bounds =
                    { Rect.Empty with
                        Width = 80
                        Height = 24
                    }

                let tree = UiLayout.arrange UiViewState.Empty "" element bounds bounds
                let buffer = CellBuffer(80, 24)
                let theme = TerminalTheme.theme palette

                UiDraw.draw
                    theme
                    (UiPrepare.update UiViewState.Empty tree)
                    ""
                    (System.Collections.Generic.HashSet())
                    ValueNone
                    theme.Text
                    buffer
                    tree
                |> ignore

                let strip =
                    UiLayout.tryFind (fun node -> node.Element.Key = "group.members") tree
                    |> Option.get

                let visible =
                    members
                    |> List.indexed
                    |> List.choose (fun (index, member_) ->
                        UiLayout.tryFind (fun node -> node.Element.Key = "group:member:" + member_.session_id) tree
                        |> Option.map (fun node -> index, node.Bounds))

                Expect.isNonEmpty visible "at least one member hue is checked"

                for index, bounds in visible do
                    Expect.equal
                        buffer[bounds.X, bounds.Y].Style.Foreground
                        palette.GroupColors[index % palette.GroupColors.Length]
                        "member order determines hue"

                let count =
                    members
                    |> List.filter (fun member_ ->
                        UiLayout.tryFind (fun node -> node.Element.Key = "group:member:" + member_.session_id) tree
                        |> Option.isNone)
                    |> List.length

                Expect.isGreaterThan count 0 "some member badges are folded"
                let row = buffer.RowText strip.Bounds.Y
                Expect.stringContains row "[▲ 1 pending]" "the primary approvals action stays visible"
                Expect.stringContains row (sprintf "[+%d (!1)]" count) "the overflow badge counts the hidden approval"
                Expect.stringContains row "[Manage]" "the Group management action stays visible"

            testCase "the palette can jump to the fallback Session while keeping its recovery actions private"
            <| fun () ->
                let initial =
                    baseState ()
                    |> note (ServerFrame.Event(HostEvent.Session(session "private")))
                    |> withPrivateRecovery

                let opened, _ = enter (group [ memberFixture "me" ]) initial

                let choices (query: string) state =
                    OmniPalette.completion
                        { OmniPaletteState.create () with
                            editor = TextEditor query
                        }
                        state
                    |> CommandCompletion.matches
                    |> List.map _.action

                let actions = choices "private" opened
                Expect.contains actions (ClientAction.SelectSession "private") "the Session is a Group jump target"
                let returned = apply (ClientAction.SelectSession "private") opened
                Expect.equal returned.active initial.active "the jump returns to the private Session"

                for query, action in
                    [
                        "retry", ClientAction.RetryPending "unconfirmed"
                        "restore", ClientAction.RestoreRecovered "recovered"
                        "copy", ClientAction.CopyRecovered "recovered"
                    ] do
                    Expect.contains (choices query initial) action "the private command is normally suggested"
                    Expect.isFalse (List.contains action (choices query opened)) "the Group hides private recovery"
                    let changed, effects = act action opened
                    Expect.isEmpty effects "a stale private recovery control cannot send or copy"

                    Expect.equal
                        changed.recoveredDrafts
                        opened.recoveredDrafts
                        "a stale control cannot restore the draft"

                    Expect.equal
                        (changed.interaction.editor (EditorKey.Message "private")).Text
                        ""
                        "hidden editor stays empty"

            testCase "Continue and explicit dispatch share a flat Group"
            <| fun () ->
                let opened, _ = enter (group [ agent "one" SessionRunState.Idle ]) (baseState ())
                let _, effects = act ClientAction.GroupContinue opened
                groupRequest (GroupRequest.Continue "group") effects |> ignore
                let _, effects = opened |> composer "a line" |> act ClientAction.ComposerEnter

                groupRequest (GroupRequest.Post("group", "a line", GroupDispatch.All)) effects
                |> ignore
        ]

let private readUntil (peer: ClientConnectionFixture) (token: CancellationToken) pick =
    let rec next () =
        task {
            let! request = peer.ReadRequest token

            match pick request with
            | Some value -> return value
            | None ->
                match request with
                | Request.Settings(id, SettingsRequest.Get _) ->
                    do! peer.Notify(ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.defaults)), token)
                | _ -> ()

                return! next ()
        }

    next ()

let private exitJourney =
    testList
        "integration"
        [
            testCaseTask "exit awaits Group post admission and reports refusals"
            <| fun () ->
                task {
                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                    let token = lifetime.Token
                    use peer = new ClientConnectionFixture(exposeSubscriptions = true)
                    let terminal = TestPresentation(108, 32)
                    let snapshot = group [ memberFixture "me" ]

                    let read label pick =
                        task {
                            use deadline = CancellationTokenSource.CreateLinkedTokenSource token
                            deadline.CancelAfter(TimeSpan.FromSeconds 5.)

                            try
                                return! readUntil peer deadline.Token pick
                            with :? OperationCanceledException ->
                                return failtestf "Timed out waiting for %s. Screen:\n%s" label terminal.Screen
                        }

                    let running =
                        TerminalClient.runWith
                            terminal.Device
                            terminal.Attachments
                            (fun _ -> Ok())
                            (Path.GetTempPath())
                            "private"
                            peer.Connection
                            token

                    do!
                        withAsyncCleanup
                            (fun () ->
                                task {
                                    do!
                                        peer.Notify(
                                            ServerFrame.Event(HostEvent.Host { instance = "exit-test" }),
                                            token
                                        )

                                    do! terminal.WaitFor("❯ ", token)
                                    terminal.Push "/groups\r"

                                    let! listId =
                                        read "list request" (function
                                            | Request.Group(id, GroupRequest.List(None, None)) -> Some id
                                            | _ -> None)

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(
                                                listId,
                                                HostReply.Group(
                                                    GroupReply.Listed([ GroupSummary.ofSnapshot snapshot ], None)
                                                )
                                            ),
                                            token
                                        )

                                    do! terminal.WaitFor("Review ·", token)
                                    do! terminal.TabToMetric("hub:list", token)
                                    terminal.Push "\r"

                                    let! subId =
                                        read "Group subscription" (function
                                            | Request.Group(id, GroupRequest.Subscribe(Some "group")) -> Some id
                                            | _ -> None)

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(
                                                subId,
                                                HostReply.Group(GroupReply.Subscribed(Some snapshot))
                                            ),
                                            token
                                        )

                                    do! terminal.WaitFor("#Review", token)

                                    let quitWhilePosting text =
                                        task {
                                            do! terminal.TabToMetric("composer:editor", token)
                                            terminal.Push(text + "\r")

                                            let! id =
                                                read "post request" (function
                                                    | Request.Group(id,
                                                                    GroupRequest.Post("group",
                                                                                      actual,
                                                                                      Galatea.Protocol.GroupDispatch.All)) when
                                                        actual = text
                                                        ->
                                                        Some id
                                                    | _ -> None)

                                            terminal.Push "\u0010quit\r"

                                            do!
                                                terminal.WaitFor(
                                                    "Waiting for message confirmation before closing.",
                                                    token
                                                )

                                            Expect.isFalse
                                                running.IsCompleted
                                                "writing a Group post alone does not complete the exit"

                                            return id
                                        }

                                    let! failed = quitWhilePosting "keep this"
                                    do! peer.Notify(problem failed "Post rejected.", token)
                                    do! terminal.WaitFor("Still open because a message was rejected.", token)
                                    do! terminal.WaitFor("keep this", token)
                                    Expect.isFalse running.IsCompleted "post refusal cancels exit"

                                    terminal.Push "\u0003"
                                    let! accepted = quitWhilePosting "leave on confirmation"
                                    let committed = post snapshot 1L None "me" "leave on confirmation"

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(accepted, HostReply.Group(receipt committed)),
                                            token
                                        )

                                    do! running.WaitAsync token
                                })
                            (fun () ->
                                task {
                                    lifetime.Cancel()
                                    do! peer.Connection.Close()
                                })
                }
        ]

let private interactions =
    testList
        "integration"
        [
            testCaseTask "terminal runtime resubscribes both slots and returns from a member with Alt+Left and /back"
            <| fun () ->
                task {
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 18.)
                    let token = cancellation.Token

                    use second = new ClientConnectionFixture(exposeSubscriptions = true)

                    use first =
                        new ClientConnectionFixture(
                            reconnect = (fun _ -> Task.FromResult(Ok second.Connection)),
                            exposeSubscriptions = true
                        )

                    let view = TestPresentation(132, 34)

                    let running =
                        TerminalClient.runWith
                            view.Device
                            view.Attachments
                            (fun _ -> Ok())
                            (Path.GetTempPath())
                            "private"
                            first.Connection
                            token

                    let read peer description pick =
                        task {
                            use deadline = CancellationTokenSource.CreateLinkedTokenSource token
                            deadline.CancelAfter(TimeSpan.FromSeconds 5.)
                            let seen = ResizeArray<Request>()

                            try
                                return!
                                    readUntil peer deadline.Token (fun request ->
                                        seen.Add request
                                        pick request)
                            with :? OperationCanceledException ->
                                return
                                    failtestf
                                        "Expected %s. Requests: %O. Focus: %O. Screen:\n%s"
                                        description
                                        (List.ofSeq seen)
                                        view.FocusedNode
                                        view.Screen
                        }

                    let sessionSubscription target =
                        function
                        | Request.SessionSubscription(id, actual) when actual = target -> Some id
                        | _ -> None

                    let confirmSession peer target =
                        task {
                            let! id =
                                read peer ("Session subscription " + sprintf "%O" target) (sessionSubscription target)

                            do! peer.Notify(ServerFrame.Reply(id, HostReply.Subscribed(target)), token)
                        }

                    let groupSubscription target =
                        function
                        | Request.Group(id, GroupRequest.Subscribe actual) when actual = target -> Some id
                        | _ -> None

                    let listRequest =
                        function
                        | Request.Group(id, GroupRequest.List(None, None)) -> Some id
                        | _ -> None

                    let reviewer = agent "reviewer" SessionRunState.Running
                    let beta = agent "beta" SessionRunState.Running
                    let snapshot = group [ memberFixture "me"; memberFixture "other"; reviewer; beta ]

                    do!
                        (withAsyncCleanup

                            (fun () ->
                                task {
                                    do! confirmSession first (Some "private")

                                    match! first.ReadRequest token with
                                    | Request.Settings(id, SettingsRequest.Get _) ->
                                        do!
                                            first.Notify(
                                                ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.defaults)),
                                                token
                                            )
                                    | request ->
                                        failtestf
                                            "Expected startup settings after the private subscription, got %O"
                                            request

                                    do! view.WaitFor("❯ ", token)
                                    view.Push "/groups\r"
                                    let! id = read first "initial Group list" listRequest

                                    do!
                                        first.Notify(
                                            ServerFrame.Reply(
                                                id,
                                                HostReply.Group(
                                                    GroupReply.Listed([ GroupSummary.ofSnapshot snapshot ], None)
                                                )
                                            ),
                                            token
                                        )

                                    do! view.WaitFor("Review ·", token)
                                    do! view.TabToMetric("hub:list", token)
                                    view.Push "\r"
                                    let! id = read first "Group subscription" (groupSubscription (Some "group"))

                                    do!
                                        first.Notify(
                                            ServerFrame.Problem
                                                {
                                                    owner = ProblemOwner.Request id
                                                    code = ProblemCode.Unavailable
                                                    text = "Group temporarily unavailable."
                                                },
                                            token
                                        )

                                    do! view.WaitFor("Group temporarily unavailable.", token)
                                    view.Push "\u001b[27u"
                                    do! view.WaitFor("Review ·", token)
                                    do! view.TabToMetric("hub:list", token)
                                    view.Push "\r"
                                    let! retry = read first "Group subscription" (groupSubscription (Some "group"))
                                    Expect.notEqual retry id "explicit reopening uses a fresh subscription request"

                                    do!
                                        first.Notify(
                                            ServerFrame.Reply(
                                                retry,
                                                HostReply.Group(GroupReply.Subscribed(Some snapshot))
                                            ),
                                            token
                                        )

                                    do! confirmSession first None
                                    do! view.WaitFor("#Review", token)
                                    do! view.WaitForAbsent("Group temporarily unavailable.", token)
                                    do! view.WaitFor("[Manage]", token)
                                    do! view.WaitFor("@reviewer", token)
                                    view.Push "note from the composer"
                                    do! view.WaitFor("[Send note]", token)
                                    do! view.ClickControl("composer:send note", token)

                                    let! noteId =
                                        read first "one-shot note" (function
                                            | Request.Group(id,
                                                            GroupRequest.Post("group",
                                                                              "note from the composer",
                                                                              Galatea.Protocol.GroupDispatch.NoteOnly)) ->
                                                Some id
                                            | _ -> None)

                                    let note = post snapshot 1L None "me" "note from the composer"
                                    do! first.Notify(live note, token)
                                    do! first.Notify(ServerFrame.Reply(noteId, HostReply.Group(receipt note)), token)
                                    do! view.WaitForAbsent("[Send note]", token)

                                    do! view.TabToMetric("conversation", token)
                                    view.Push "\r"
                                    do! view.TabToMetric("composer:editor", token)

                                    Expect.isFalse
                                        (view.ScreenContains "Available in a private session.")
                                        "Enter on the Group timeline does not request private details"


                                    let pending =
                                        { snapshot with
                                            members =
                                                [
                                                    memberFixture "me"
                                                    memberFixture "other"
                                                    waiting "reviewer" (approval "review")
                                                    waiting "beta" (question "review" "Choose a direction" [ "North" ])
                                                ]
                                        }

                                    do! first.Notify(ServerFrame.Event(HostEvent.GroupUpdated pending), token)
                                    do! view.WaitFor("▲ 2 pending", token)

                                    Expect.isFalse
                                        (view.ScreenContains "Authorize shell?")
                                        "group arrivals do not open the dock"

                                    do! view.ClickControl("group:pending", token)
                                    do! view.WaitFor("Authorize shell?", token)
                                    do! view.WaitFor("echo review", token)

                                    do!
                                        view.WaitForFocusedMetric(
                                            (PanelList.GroupQuestionOptions(reviewer.session_id, "review")).terminalKey,
                                            token
                                        )

                                    view.Push "\u001b[C"
                                    do! view.WaitFor("Choose a direction", token)
                                    let questionButton = PanelKeys.button PanelKind.Question

                                    let pressQuestionButton button =
                                        task {
                                            let key = questionButton button
                                            let! _ = view.WaitForBounds(key, token)
                                            do! view.TabToMetric(key, token)
                                            view.Push "\r"
                                        }

                                    do! pressQuestionButton (("detail:previous-member:" + beta.session_id))

                                    do! view.WaitFor("Authorize shell?", token)

                                    do! pressQuestionButton (("detail:next-member:" + reviewer.session_id))

                                    do! view.WaitFor("Choose a direction", token)

                                    do! pressQuestionButton (("detail:previous-member:" + beta.session_id))

                                    do! view.WaitFor("Authorize shell?", token)

                                    do!
                                        view.WaitForFocusedMetric(
                                            (PanelList.GroupQuestionOptions(reviewer.session_id, "review")).terminalKey,
                                            token
                                        )

                                    view.Push "\r"

                                    let! approvalId =
                                        read first "reviewer's approval answer" (function
                                            | Request.Answer(id, sid, "review", _) when sid = reviewer.session_id ->
                                                Some id
                                            | _ -> None)

                                    do! view.WaitFor("Submitting answer…", token)
                                    do! pressQuestionButton (("detail:next-member:" + reviewer.session_id))

                                    do! view.WaitFor("Choose a direction", token)

                                    do!
                                        view.WaitForFocusedMetric(
                                            (PanelList.GroupQuestionOptions(beta.session_id, "review")).terminalKey,
                                            token
                                        )

                                    view.Push "\r"

                                    let! id =
                                        read first "beta's answer" (function
                                            | Request.Answer(id, sid, "review", "North") when sid = beta.session_id ->
                                                Some id
                                            | _ -> None)

                                    do!
                                        first.Notify(
                                            ServerFrame.Reply(
                                                id,
                                                HostReply.Accepted(AdmissionKind.Answer, beta.session_id, "review", 1L)
                                            ),
                                            token
                                        )

                                    do!
                                        first.Notify(
                                            ServerFrame.Problem
                                                {
                                                    owner = ProblemOwner.Request approvalId
                                                    code = ProblemCode.Refused
                                                    text = "Approval could not be recorded."
                                                },
                                            token
                                        )

                                    do! view.WaitFor("Authorize shell?", token)
                                    do! view.WaitFor("! Approval could not be recorded.", token)

                                    do!
                                        view.WaitForNoBounds(
                                            questionButton (("detail:next-member:" + reviewer.session_id)),
                                            token
                                        )

                                    let openReviewer () =
                                        task {
                                            do!
                                                pressQuestionButton (
                                                    ("detail:open-member-session:" + reviewer.session_id)
                                                )

                                            do! confirmSession first (Some reviewer.session_id)
                                            do! view.WaitFor("Return to group #Review", token)
                                        }

                                    do! openReviewer ()

                                    do!
                                        first.Notify(
                                            post snapshot 41L None "me" "retained during private view" |> live,
                                            token
                                        )

                                    view.Push "\u001b[1;3D"
                                    do! view.WaitFor("retained during private view", token)
                                    do! view.ClickControl("group:pending", token)
                                    do! view.WaitFor("Authorize shell?", token)

                                    do! openReviewer ()

                                    first.Disconnect()
                                    do! view.WaitFor("Connection dropped", token)
                                    view.Push "\u0010reconnect\r"
                                    let mutable groupRequestId = None
                                    let mutable detailRequestId = None

                                    let! groupId, detailId =
                                        read second "Group subscription and reviewer detail lookup" (fun request ->
                                            match request with
                                            | Request.SessionSubscription(_, Some sid) ->
                                                failtestf
                                                    "Session %s subscribed before reconnect detail confirmation"
                                                    sid
                                            | Request.Group(id, GroupRequest.Subscribe(Some "group")) ->
                                                groupRequestId <- Some id
                                            | Request.GetSession(id, sid) when sid = reviewer.session_id ->
                                                detailRequestId <- Some id
                                            | _ -> ()

                                            Option.map2
                                                (fun group detail -> group, detail)
                                                groupRequestId
                                                detailRequestId)

                                    do!
                                        second.Notify(
                                            ServerFrame.Reply(
                                                detailId,
                                                HostReply.SessionDetail(session reviewer.session_id)
                                            ),
                                            token
                                        )

                                    do! confirmSession second (Some reviewer.session_id)

                                    let latest = { snapshot with latest_seq = 76L }

                                    do!
                                        second.Notify(
                                            ServerFrame.Reply(
                                                groupId,
                                                HostReply.Group(GroupReply.Subscribed(Some latest))
                                            ),
                                            token
                                        )

                                    let! id =
                                        read second "Group history after sequence 41" (function
                                            | Request.Group(id, GroupRequest.History("group", Some 41L)) -> Some id
                                            | _ -> None)

                                    do!
                                        second.Notify(
                                            history
                                                "group"
                                                [ post snapshot 76L None "other" "restored on reconnect" ]
                                                None
                                                id,
                                            token
                                        )

                                    do! view.WaitForFocusedRegion("composer", token)
                                    view.Push "/back\r"
                                    do! view.WaitFor("restored on reconnect", token)
                                    do! view.WaitFor("#Review", token)

                                    view.Push "/resume\r"

                                    let! id =
                                        read second "Hub Sessions" (function
                                            | Request.Sessions(id, _) -> Some id
                                            | _ -> None)

                                    let unrelated =
                                        {
                                            snapshot = session "unrelated" |> SessionSummary.ofDetail
                                            activity = ""
                                            priority = 0L
                                            last_activity = 0L
                                        }

                                    do!
                                        second.Notify(
                                            ServerFrame.Reply(
                                                id,
                                                HostReply.Sessions(SessionPage.create [ unrelated ] None)
                                            ),
                                            token
                                        )

                                    do! view.WaitFor("unrelated", token)
                                    do! view.TabToMetric("hub:list", token)
                                    view.Push "\r"
                                    do! confirmSession second (Some "unrelated")
                                    let! cleared = read second "Group unsubscription" (groupSubscription None)

                                    do!
                                        second.Notify(
                                            ServerFrame.Reply(cleared, HostReply.Group(GroupReply.Subscribed None)),
                                            token
                                        )

                                    do! view.WaitForAbsent("Return to group #Review", token)
                                })

                            (fun () ->
                                task {
                                    cancellation.Cancel()
                                    do! running
                                }))
                }
        ]

let private managementJourney =
    testList
        "group editor/integration"
        [
            testCaseTask "Hub creates a Group from a saved team and renders the Lead in its member strip"
            <| fun () ->
                task {
                    let terminal = TestPresentation(120, 40)
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                    let token = deadline.Token
                    use peer = new ClientConnectionFixture()
                    let cwd = Directory.GetCurrentDirectory()

                    let running =
                        TerminalClient.runWith
                            terminal.Device
                            terminal.Attachments
                            (fun _ -> Ok())
                            cwd
                            "private"
                            peer.Connection
                            token

                    do!
                        withAsyncCleanup
                            (fun () ->
                                task {
                                    do! terminal.WaitFor("❯ ", token)
                                    terminal.Push "/hub\r"

                                    let! id =
                                        readUntil peer token (function
                                            | Request.Group(id, GroupRequest.List(None, None)) -> Some id
                                            | _ -> None)

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(id, HostReply.Group(GroupReply.Listed([], None))),
                                            token
                                        )

                                    do! terminal.WaitFor("Create from preset…", token)
                                    do! terminal.TabToMetric("hub:list", token)
                                    terminal.Push "\u001b[B\u001b[B\u001b[B\r"

                                    let! id =
                                        readUntil peer token (function
                                            | Request.GroupPreset(id, GroupPresetRequest.List) -> Some id
                                            | _ -> None)

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(
                                                id,
                                                HostReply.GroupPreset(GroupPresetReply.Listed [ "team" ])
                                            ),
                                            token
                                        )

                                    let button = PanelKeys.button PanelKind.GroupEditor

                                    let press key =
                                        task {
                                            do! terminal.TabToMetric(button key, token)
                                            terminal.Push "\r"
                                        }

                                    do! press "preset:team"

                                    let! id =
                                        readUntil peer token (function
                                            | Request.GroupPreset(id, GroupPresetRequest.Get name) when
                                                name.value = "team"
                                                ->
                                                Some id
                                            | _ -> None)

                                    let lead: GroupPresetMember =
                                        {
                                            handle = "lead"
                                            role_prompt = Some "Coordinate"
                                            profile = None
                                            provider = None
                                            model = None
                                            reasoning_effort = Galatea.Protocol.Change.Keep
                                            is_coordinator = true
                                            workspace = GroupWorkspace.DirRo
                                        }

                                    let preset =
                                        {
                                            name = "team"
                                            title = "Team"

                                            members = [ lead ]
                                        }

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(id, HostReply.GroupPreset(GroupPresetReply.Found preset)),
                                            token
                                        )

                                    do! terminal.WaitFor("@lead · Coordinator · dir ro", token)
                                    do! press "preset-use"

                                    let! id, path =
                                        readUntil peer token (function
                                            | Request.Group(id, GroupRequest.CreateFromPreset(name, path)) when
                                                name.value = "team"
                                                ->
                                                Some(id, path)
                                            | _ -> None)

                                    Expect.equal path.value cwd "selected target"

                                    let member_ =
                                        { agent "lead" SessionRunState.Idle with
                                            is_coordinator = true
                                            workspace = GroupWorkspace.DirRo
                                        }

                                    let snapshot =
                                        { group [ member_ ] with
                                            title = "Team"
                                        }

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(id, HostReply.Group(GroupReply.Saved snapshot.group_id)),
                                            token
                                        )

                                    let! detail =
                                        readUntil peer token (function
                                            | Request.Group(id, GroupRequest.Subscribe(Some group)) when
                                                group = snapshot.group_id
                                                ->
                                                Some id
                                            | _ -> None)

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(
                                                detail,
                                                HostReply.Group(GroupReply.Subscribed(Some snapshot))
                                            ),
                                            token
                                        )

                                    do! terminal.WaitFor("[@lead · Coordinator · dir ro]", token)
                                })
                            (fun () ->
                                task {
                                    deadline.Cancel()
                                    do! running
                                })
                }

            testCaseTask "the group editor edits a coding template and opens a scoped directory picker"
            <| fun () ->
                task {
                    let terminal = TestPresentation(80, 24)
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                    let token = deadline.Token
                    use peer = new ClientConnectionFixture()
                    let cwd = System.IO.Directory.GetCurrentDirectory()

                    let running =
                        TerminalClient.runWith
                            terminal.Device
                            terminal.Attachments
                            (fun _ -> Ok())
                            cwd
                            "private"
                            peer.Connection
                            token

                    do!
                        withAsyncCleanup
                            (fun () ->
                                task {
                                    do! terminal.WaitFor("❯ ", token)
                                    terminal.Push "/groups\r"

                                    let! query =
                                        readUntil peer token (function
                                            | Request.Group(id, GroupRequest.List(None, None)) -> Some id
                                            | _ -> None)

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(query, HostReply.Group(GroupReply.Listed([], None))),
                                            token
                                        )

                                    do! terminal.WaitFor("+ New group…", token)
                                    do! terminal.TabToMetric("hub:list", token)
                                    terminal.Push "\u001b[1;3C"
                                    do! terminal.WaitFor("◇ New group", token)

                                    let button = PanelKeys.button PanelKind.GroupEditor

                                    let fill field value =
                                        task {
                                            do!
                                                terminal.TabToMetric(
                                                    PanelKeys.entry PanelKind.GroupEditor (FormField.Group field),
                                                    token
                                                )

                                            terminal.Push value
                                        }

                                    do! fill (GroupField.Group GroupHeaderField.Title) "Tech Roundtable"
                                    do! terminal.ClickControl(button "new-group-agent", token)
                                    do! fill (GroupField.Member(0, GroupMemberField.Handle)) "architect"
                                    do! fill (GroupField.Member(0, GroupMemberField.RolePrompt)) "Design the change"
                                    do! terminal.WaitFor("Role / Persona prompt", token)
                                    let folder = GroupField.Member(0, GroupMemberField.Workdir)
                                    do! terminal.TabToMetric(button (("detail:browse:" + folder.key)), token)
                                    terminal.Push "\r"
                                    do! terminal.WaitFor("Choose Working directory", token)
                                    do! terminal.WaitForAbsent("Reading local filesystem…", token)

                                    let choose = PanelKeys.button PanelKind.PathPicker "path-select-folder"

                                    do! terminal.TabToMetric(choose, token)
                                    terminal.Push "\r"

                                    do!
                                        terminal.WaitForFocusedMetric(
                                            PanelKeys.entry PanelKind.GroupEditor (FormField.Group folder),
                                            token
                                        )

                                    let choose field =
                                        task {
                                            let id = GroupField.Member(0, field)

                                            do!
                                                terminal.TabToMetric(
                                                    button ("detail:choice:" + id.key + ":next"),
                                                    token
                                                )

                                            terminal.Push "\r"
                                        }

                                    do! choose GroupMemberField.Coordinator
                                    do! choose GroupMemberField.Workspace
                                    let presetField = FormField.Group(GroupField.Group GroupHeaderField.PresetName)
                                    do! terminal.TabToMetric(PanelKeys.entry PanelKind.GroupEditor presetField, token)
                                    terminal.Push "roundtable"
                                    do! terminal.TabToMetric(button "preset-save", token)
                                    terminal.Push "\r"

                                    let! presetId, preset =
                                        readUntil peer token (function
                                            | Request.GroupPreset(id, GroupPresetRequest.Save preset) ->
                                                Some(id, preset)
                                            | _ -> None)

                                    Expect.equal preset.name "roundtable" "saved editor definition"

                                    Expect.equal
                                        (preset.members.Head.is_coordinator, preset.members.Head.workspace)
                                        (true, GroupWorkspace.Worktree)
                                        "selected Lead and Worktree"

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(
                                                presetId,
                                                HostReply.GroupPreset(GroupPresetReply.Saved preset)
                                            ),
                                            token
                                        )

                                    do! terminal.TabToMetric(button "preset-delete", token)
                                    terminal.Push "\r"
                                    do! terminal.WaitFor("Confirm deletion", token)
                                    terminal.Push "\r"

                                    let! deleteId =
                                        readUntil peer token (function
                                            | Request.GroupPreset(id, GroupPresetRequest.Delete name) when
                                                name.value = "roundtable"
                                                ->
                                                Some id
                                            | _ -> None)

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(
                                                deleteId,
                                                HostReply.GroupPreset(GroupPresetReply.Deleted "roundtable")
                                            ),
                                            token
                                        )

                                    do! terminal.WaitForAbsent("Confirm deletion", token)
                                    terminal.Push "\u0013"

                                    let! id, members =
                                        readUntil peer token (function
                                            | Request.Group(id,
                                                            GroupRequest.Create("Tech Roundtable",

                                                                                members)) -> Some(id, members)
                                            | _ -> None)

                                    for member_ in members do
                                        match member_ with
                                        | GroupMemberSpec.InlineAgent spec ->
                                            Expect.isFalse
                                                (spec.workspace = InlineWorkspace.None)
                                                "coding template can use its workdir"

                                            Expect.equal
                                                (spec.workspace.directory |> Option.map _.value)
                                                (Some cwd)
                                                "directory picker writes the corresponding inline field"
                                        | _ -> failtest "Expected an inline coding member"

                                    let snapshot =
                                        { group
                                              [
                                                  agent "architect" SessionRunState.Idle
                                                  agent "reviewer" SessionRunState.Idle
                                              ] with
                                            title = "Tech Roundtable"
                                        }

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(id, HostReply.Group(GroupReply.Saved snapshot.group_id)),
                                            token
                                        )

                                    let! detail =
                                        readUntil peer token (function
                                            | Request.Group(id, GroupRequest.Subscribe(Some group)) when
                                                group = snapshot.group_id
                                                ->
                                                Some id
                                            | _ -> None)

                                    do!
                                        peer.Notify(
                                            ServerFrame.Reply(
                                                detail,
                                                HostReply.Group(GroupReply.Subscribed(Some snapshot))
                                            ),
                                            token
                                        )

                                    do! terminal.WaitFor("@all (2)", token)
                                    do! terminal.WaitFor("No messages yet.", token)
                                })
                            (fun () ->
                                task {
                                    deadline.Cancel()
                                    do! running
                                })
                }
        ]

let private permissionFocusJourney =
    testList
        "integration"
        [
            testCaseTask "Shift+Tab moves focus in a Group and in local Shell mode"
            <| fun () ->
                task {
                    let initial = baseState ()
                    let snapshot = group [ memberFixture "me" ]
                    let opened, _ = enter snapshot initial

                    let groupState = note (live (post snapshot 1L None "me" "Group timeline")) opened

                    let shellState = apply (ClientAction.SetShellMode true) initial

                    for surface, state in [ "Group", groupState; "Shell", shellState ] do
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                        let token = cancellation.Token
                        let terminal = TestPresentation(100, 30)
                        let actions = System.Collections.Concurrent.ConcurrentQueue<ClientAction>()

                        let inputs: TerminalClientView.FrameInputs =
                            {
                                columns = 100
                                lines = 30
                                palette = TerminalTheme.createForBackground None
                                pulse = 0
                                dispatch = actions.Enqueue


                                terminalLink = None
                                nextCompanionDisplay = fun display -> display.Next
                                nextCompanionCharacter = None
                                renderAvatar = None
                            }

                        let app, running =
                            startView terminal (fun () -> TerminalClientView.render inputs state) token

                        do!
                            (withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! terminal.TabToMetric("composer:editor", token)
                                        terminal.Push "\u001b[Z"

                                        let! moved =
                                            TestWait.Until(
                                                (fun () ->
                                                    (terminal.FocusedNode |> Option.map _.MetricName)
                                                    <> Some "composer:editor"),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue moved (surface + " moves backward from the composer")

                                        Expect.isFalse
                                            (actions
                                             |> Seq.exists (function
                                                 | ClientAction.CyclePermissionMode -> true
                                                 | _ -> false))
                                            (surface + " leaves permission mode alone")
                                    })

                                (fun () -> stopView app running))
                }
        ]

let private noticeJourney =
    testList
        "integration"
        [
            testCaseTask "exit Alerts describe drafts on other surfaces and keep actions scoped"
            <| fun () ->
                task {
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let token = cancellation.Token
                    let initial = baseState () |> withPrivateRecovery
                    let snapshot = group [ memberFixture "me" ]
                    let opened, _ = enter snapshot initial

                    let opened = note (live (post snapshot 1L None "me" "Group timeline marker")) opened

                    let notice = apply (ClientAction.OpenPanel PanelKind.Notice)
                    let terminal = TestPresentation(100, 30)
                    let mutable state = notice initial

                    let inputs: TerminalClientView.FrameInputs =
                        {
                            columns = 100
                            lines = 30
                            palette = TerminalTheme.createForBackground None
                            pulse = 0
                            dispatch = ignore


                            terminalLink = None
                            nextCompanionDisplay = fun display -> display.Next
                            nextCompanionCharacter = None
                            renderAvatar = None
                        }

                    let app, running =
                        startView terminal (fun () -> TerminalClientView.render inputs state) token

                    do!
                        withAsyncCleanup
                            (fun () ->
                                task {
                                    let privateScope = state.panel.Value.keyScope
                                    let retry = privateScope.key "retry-admission:unconfirmed"
                                    let restore = privateScope.key "restore-recovered:recovered"
                                    let! _ = terminal.WaitForBounds(retry, token)
                                    let! _ = terminal.WaitForBounds(restore, token)
                                    state <- apply ClientAction.HandleInterrupt opened
                                    app.Invalidate()
                                    do! terminal.WaitFor("Recovered drafts in other chats.", token)
                                    do! terminal.WaitForNoBounds(retry, token)
                                    do! terminal.WaitForNoBounds(restore, token)
                                    do! terminal.WaitForNoBounds(privateScope.key "copy-recovered:recovered", token)

                                    let submitted, effects =
                                        opened |> composer "Group recovery marker" |> act ClientAction.ComposerEnter

                                    let id =
                                        groupRequest
                                            (GroupRequest.Post(
                                                "group",
                                                "Group recovery marker",
                                                Galatea.Protocol.GroupDispatch.All
                                            ))
                                            effects

                                    state <-
                                        submitted |> composer "newer typing" |> refusal id "Post refused." |> notice

                                    app.Invalidate()
                                    let groupScope = state.panel.Value.keyScope
                                    let restore = groupScope.key ("restore-recovered:" + id)
                                    let copy = groupScope.key ("copy-recovered:" + id)
                                    let! _ = terminal.WaitForBounds(restore, token)
                                    let! _ = terminal.WaitForBounds(copy, token)

                                    state <-
                                        state
                                        |> apply (ClientAction.NewSession "another-private")
                                        |> apply ClientAction.HandleInterrupt

                                    app.Invalidate()
                                    do! terminal.WaitFor("group Review", token)
                                    do! terminal.WaitForNoBounds(restore, token)
                                    do! terminal.WaitForNoBounds(copy, token)
                                    return ()
                                })
                            (fun () -> stopView app running)
                }
        ]

let private existingTests =
    [
        unitTests
        interactions
        managementJourney
        noticeJourney
        permissionFocusJourney
        exitJourney
    ]


let private workspaceAndCockpit =
    let sessionPage cursor ids : SessionPage =
        SessionPage.create
            [
                for id in ids do
                    yield
                        {
                            snapshot = session id |> SessionSummary.ofDetail
                            activity = "idle"
                            priority = 2L
                            last_activity = 0L
                        }
            ]
            cursor

    let sessionRequest effects =
        sends effects
        |> List.pick (function
            | Request.Sessions(id, query) -> Some(id, query)
            | _ -> None)

    let editorText state = (ClientState.composerEditor state).Text

    let changeQuery query =
        apply (ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.HubQuery, query)))

    let render width height =
        ClientPanelTestFixture.frame width height ignore

    testList
        "workspace and cockpit/unit"
        [
            testCase "empty workspace offers three typed template rows in a single grouped list"
            <| fun () ->
                let state = listed [] (baseState ())
                let screen, tree = render 80 24 state
                Expect.stringContains screen "Create from preset…" "presets available"
                Expect.stringContains screen "+ New group…" "custom template visible"

                let key = PanelList.Hub.terminalKey

                match (ClientPanelTestFixture.find key tree).Element.Node with
                | ListBox spec ->
                    Expect.equal
                        (spec.SectionHeaders |> Seq.map (fun i -> spec.Items[i]) |> Seq.toList)
                        [ "Groups"; "Sessions" ]
                        "one list renders both headings"
                | _ -> failtest "Expected the grouped list"

                let editor, _ = ClientPanelTestFixture.routeFocused "Alt+Right" state
                let screen, _ = render 80 24 editor
                Expect.stringContains screen "Title" "editor offers a title"
                Expect.isFalse (screen.Contains "@bob") "no prefilled roster"
                Expect.equal editor.panel.Value.name PanelKind.GroupEditor "activation enters the editor"

            testCase "Hub searches both directories on the Host and ignores the previous Group query"
            <| fun () ->
                let opened, effects = act ClientAction.OpenHubGroups (baseState ())
                let groupId = groupRequest (GroupRequest.List(None, None)) effects
                let olderSession, _ = sessionRequest effects

                let first =
                    { group [] with
                        group_id = "first"
                        title = "Review desk"
                    }

                let second =
                    { group [ memberFixture "Reviewer" ] with
                        group_id = "second"
                        title = "Notes"
                        updated_at = 1L
                    }

                let third =
                    { group [] with
                        group_id = "third"
                        title = "Planning"
                    }

                let filtered, effects =
                    opened |> changeQuery "  review  " |> act (ClientAction.SearchSessions None)

                let sessionId, query = sessionRequest effects
                Expect.equal query.query (Some "review") "Sessions use the normalized query"
                let searched = groupRequest (GroupRequest.List(Some "review", None)) effects

                let filtered =
                    filtered
                    |> note (
                        ServerFrame.Reply(
                            sessionId,
                            HostReply.Sessions(sessionPage (Some "s-next") [ "review-session" ])
                        )
                    )
                    |> note (ServerFrame.Reply(olderSession, HostReply.Sessions(sessionPage None [ "stale" ])))
                    |> note (
                        ServerFrame.Reply(
                            searched,
                            HostReply.Group(GroupReply.Listed(List.map GroupSummary.ofSnapshot [ first; second ], None))
                        )
                    )
                    |> note (
                        ServerFrame.Reply(
                            groupId,
                            HostReply.Group(GroupReply.Listed([ GroupSummary.ofSnapshot third ], None))
                        )
                    )

                Expect.equal
                    (browserIds filtered)
                    [ "first"; "second" ]
                    "late replies do not replace the active Group search"

                let screen, _ = render 120 40 filtered
                Expect.stringContains screen "Review desk" "a title matches"
                Expect.stringContains screen "Notes" "a handle matches case-insensitively"
                Expect.isLessThan (screen.IndexOf "Notes") (screen.IndexOf "Review desk") "matches sort by recency"
                Expect.isFalse (screen.Contains "Planning") "unmatched groups stay hidden"

                let disconnected, _ =
                    ClientTransition.update 0L (ClientEvent.Disconnected "offline") filtered

                let _, effects = ClientTransition.update 0L ClientEvent.Reconnected disconnected
                groupRequest (GroupRequest.List(Some "review", None)) effects |> ignore

            testCase "Enter opens the visible fallback Session after the focused group is deleted"
            <| fun () ->
                let opened, effects = act ClientAction.OpenHubSessions (baseState ())
                let sid, _ = sessionRequest effects
                let cid = groupRequest (GroupRequest.List(None, None)) effects
                let snapshot = group []

                let loaded =
                    opened
                    |> note (ServerFrame.Reply(sid, HostReply.Sessions(sessionPage None [ "session-a"; "session-b" ])))
                    |> note (
                        ServerFrame.Reply(
                            cid,
                            HostReply.Group(GroupReply.Listed([ GroupSummary.ofSnapshot snapshot ], None))
                        )
                    )

                let press key =
                    ClientPanelTestFixture.routeFocused key >> fst

                let onSession = press "Down" loaded

                Expect.equal
                    onSession.panel.Value.sessions.Value.focusedRow
                    (Some(HubRowId.Session "session-b"))
                    "Session B has focus first"

                let onGroup = press "Home" onSession

                Expect.equal
                    onGroup.panel.Value.sessions.Value.focusedRow
                    (Some(HubRowId.Group "group"))
                    "focus moves to the Group"

                let removed = note (ServerFrame.Event(HostEvent.GroupDeleted "group")) onGroup
                let _, tree = render 110 40 removed
                let key = PanelList.Hub.terminalKey

                match (ClientPanelTestFixture.find key tree).Element.Node with
                | ListBox spec -> Expect.stringContains spec.Items[spec.Selected] "session-a" "Session A is highlighted"
                | _ -> failtest "Expected the grouped list"

                let active = press "Enter" removed
                Expect.equal active.active (ActiveSurface.Session "session-a") "Enter opens the highlighted Session"

            testCase "live and subscribed snapshots refresh only matching local Hub group summaries"
            <| fun () ->
                let original = group [ memberFixture "old-handle" ]

                let other =
                    { group [] with
                        group_id = "other"
                        title = "Other group"
                        updated_at = 1L
                    }

                let opened, _ =
                    listed [ original; other ] (baseState ())
                    |> manage (GroupAction.Open original.group_id)
                    |> subscribe original

                let updated =
                    { original with
                        title = "New title"
                        updated_at = 2L
                    }

                let live, effects =
                    receive (ServerFrame.Event(HostEvent.GroupUpdated updated)) opened

                Expect.isEmpty (sends effects) "live snapshots refresh the list locally"

                let refreshed =
                    { updated with
                        members = [ memberFixture "new-handle" ]
                    }

                let subscribed, _ = subscribe refreshed live

                Expect.equal
                    live.groupSummaries
                    (List.map GroupSummary.ofSnapshot [ updated; other ])
                    "the live snapshot replaces the matching summary"

                Expect.equal
                    subscribed.groupSummaries
                    (List.map GroupSummary.ofSnapshot [ refreshed; other ])
                    "the subscription snapshot also refreshes the matching summary"

                let workspace = apply ClientAction.OpenHubGroups subscribed
                let screen, _ = render 110 40 workspace

                Expect.isLessThan
                    (screen.IndexOf "New title")
                    (screen.IndexOf "Other group")
                    "group rows use the new recency"

                let filtered, _ = workspace |> changeQuery "new-handle" |> render 110 40
                Expect.stringContains filtered "New title" "Hub filters using the fresh handle"

            testCase "more Sessions passes focus to the first new Session"
            <| fun () ->
                let opened, effects = act ClientAction.OpenHubSessions (baseState ())
                let id, _ = sessionRequest effects

                let first =
                    opened
                    |> note (ServerFrame.Reply(id, HostReply.Sessions(sessionPage (Some "more") [ "old" ])))
                    |> apply (ClientAction.UpdatePanel(PanelAction.SetHubRow(Some(HubRowId.MoreSessions "more"))))

                let paging, effects = act (ClientAction.SearchSessions(Some "more")) first
                let id, _ = sessionRequest effects

                let next =
                    note (ServerFrame.Reply(id, HostReply.Sessions(sessionPage None [ "old"; "new" ]))) paging

                Expect.equal
                    next.panel.Value.sessions.Value.focusedRow
                    (Some(HubRowId.Session "new"))
                    "focus follows new entries"

                let active, _ = ClientPanelTestFixture.routeFocused "Alt+Right" next
                Expect.equal active.active (ActiveSurface.Session "new") "the new Session is actionable"

            testCase "group arrows never follow the previous child Session's tree"
            <| fun () ->
                let root = session "root"

                let child id =
                    { session id with
                        parent = Some root.session
                        root = root.session
                    }

                let member_ = agent "worker" SessionRunState.Idle

                let state =
                    baseState ()
                    |> note (ServerFrame.Event(HostEvent.Session root))
                    |> note (ServerFrame.Event(HostEvent.Session(child "child-a")))
                    |> note (ServerFrame.Event(HostEvent.Session(child "child-b")))
                    |> apply (ClientAction.SelectSession "child-a")

                let opened, _ = enter (group [ member_ ]) state

                for direction in [ SpatialNavigation.Back; SpatialNavigation.EmptyBack ] do
                    let next = apply (ClientAction.Navigate direction) opened
                    Expect.equal next.active opened.active "back opens Hub in the group surface"
                    Expect.equal next.panel.Value.name PanelKind.Hub "the group returns to Hub"

                let memberChat = apply (ClientAction.Navigate SpatialNavigation.Forward) opened
                Expect.equal memberChat.selected member_.session_id "forward uses group members"

                for direction in [ SpatialNavigation.Previous; SpatialNavigation.Next ] do
                    let memberChat = apply (ClientAction.Navigate direction) opened
                    Expect.equal memberChat.selected member_.session_id "vertical navigation enters the group roster"

            testCase "/back returns from an ordinary child Session to its parent"
            <| fun () ->
                let parent = session "parent"

                let child =
                    { session "child" with
                        parent = Some parent.session
                        root = parent.session
                    }

                let opened =
                    baseState ()
                    |> note (ServerFrame.Event(HostEvent.Session parent))
                    |> note (ServerFrame.Event(HostEvent.Session child))
                    |> apply (ClientAction.SelectSession child.session)

                Expect.isNone opened.groupReturn "the child has no Group return"
                let typed = apply (ClientAction.TypeComposerText "/back") opened
                let returned, _ = ClientPanelTestFixture.routeFocused "Enter" typed
                Expect.equal returned.active (ActiveSurface.Session parent.session) "the slash command opens the parent"

            testCase "space navigation preserves drafts and returns through group siblings"
            <| fun () ->
                let a = agent "alpha" SessionRunState.Idle
                let b = agent "beta" SessionRunState.Idle
                let state, _ = enter (group [ a; b ]) (baseState ())
                let state = composer "group draft" state

                let moved, _ = ClientPanelTestFixture.routeFocused "Left" state
                Expect.isNone moved.panel "nonempty Left stays in the draft"
                Expect.equal (editorText moved) "group draft" "Left does not clear text"

                let opened, _ = ClientPanelTestFixture.routeFocused "Alt+Left" moved
                Expect.equal opened.panel.Value.name PanelKind.Hub "Alt+Left opens Hub with a draft"
                let state, _ = ClientPanelTestFixture.routeFocused "Alt+Left" opened
                Expect.equal (editorText state) "group draft" "Hub closes back to the group"

                let navigate value = apply (ClientAction.Navigate value)
                let first = navigate SpatialNavigation.Forward state
                Expect.equal first.selected a.session_id "Alt+Right enters the first member"
                let next = first |> composer "private draft" |> navigate SpatialNavigation.Next
                Expect.equal next.selected b.session_id "Alt+Down enters the next member"
                let wrapped = navigate SpatialNavigation.Next next
                Expect.equal wrapped.selected a.session_id "Alt+Down wraps in group order"
                let prior = navigate SpatialNavigation.Previous next
                Expect.equal (editorText prior) "private draft" "Alt+Up restores the member draft"
                let returned = navigate SpatialNavigation.Back prior
                Expect.equal (editorText returned) "group draft" "Alt+Left returns to the same group with its draft"

                let empty = composer "" returned
                let browser, _ = ClientPanelTestFixture.routeFocused "Left" empty
                Expect.equal browser.panel.Value.name PanelKind.Hub "bare Left from empty group opens Hub"

            testCase "80-column member strip retains approval access and a compact empty hint"
            <| fun () ->
                let members =
                    [
                        yield agent "running" SessionRunState.Running
                        for i in 1..8 do
                            yield waiting (sprintf "review-member-%d" i) (approval "same")
                    ]

                let state, _ = enter (group members) (baseState ())
                let screen, _ = render 80 24 state

                for label in
                    [
                        "[Hub]"
                        "[Manage]"
                        "▲ 8 pending"
                        "Answer (8)"
                        "→ @all"
                        "No messages yet."
                        "Working…"
                    ] do
                    Expect.stringContains screen label label

                Expect.isFalse (screen.Contains "Authorize shell?") "approval body waits for an explicit action"

                Expect.isFalse (screen.Contains "Ask everyone") "the empty hint is passive"

            testCase "mention posts leave recipient parsing to the Host"
            <| fun () ->
                let coder = agent "coder" SessionRunState.Running
                let review = agent "review" SessionRunState.Idle
                let state, _ = enter (group [ coder; review ]) (baseState ())
                let state = composer "@coder @review @coder/file" state
                let screen, _ = render 80 24 state

                Expect.stringContains screen "→ @coder, @review" "the horizon shows the mode"

                let _, effects = act ClientAction.ComposerEnter state

                groupRequest
                    (GroupRequest.Post("group", editorText state, GroupDispatch.Handles [ "coder"; "review" ]))
                    effects
                |> ignore

                let fileOnly = composer "@coder/file @review.fs" state
                let _, effects = act ClientAction.ComposerEnter fileOnly

                groupRequest
                    (GroupRequest.Post("group", editorText fileOnly, Galatea.Protocol.GroupDispatch.All))
                    effects
                |> ignore

            testCase "question navigation preserves the selected member, text and options until exact settlement"
            <| fun () ->
                let alpha = waiting "alpha" (question "shared" "Alpha?" [ "one"; "two" ])
                let bravo = waiting "bravo" (question "shared" "Bravo?" [ "one"; "two" ])
                let snapshot = group [ alpha; agent "bravo" SessionRunState.Running ]
                let opened, _ = enter snapshot (baseState ())
                let a = apply (ClientAction.OpenGroupQuestion alpha.session_id) opened
                let a, _ = ClientPanelTestFixture.routeFocused "Down" a

                Expect.isSome
                    (a.activeGroup.Value.answerOptions.TryFind(alpha.session_id, "shared"))
                    "Alpha's selected choice is saved"

                let a =
                    apply (ClientAction.AppendQuestionAnswer(alpha.session_id, "shared", "Alpha text")) a

                let concurrent =
                    note
                        (ServerFrame.Event(
                            HostEvent.GroupUpdated
                                { snapshot with
                                    members = [ alpha; bravo ]
                                }
                        ))
                        a

                Expect.equal concurrent.focusOrigin a.focusOrigin "arriving Bravo leaves focus alone"
                Expect.equal concurrent.groupQuestion (Some(alpha.session_id, "shared")) "Alpha remains selected"
                let b, _ = ClientPanelTestFixture.routeFocused "Right" concurrent
                Expect.equal b.groupQuestion (Some(bravo.session_id, "shared")) "Right on choices switches members"

                let b =
                    apply (ClientAction.AppendQuestionAnswer(bravo.session_id, "shared", "Bravo text")) b

                let answer = "question:entry:answer:shared"

                let b =
                    { b with
                        interaction =
                            { b.interaction with
                                terminal =
                                    { b.interaction.terminal with
                                        FocusedKey = b.panel.Value.ControlKey answer
                                        FocusedRegion = FocusRegion.Panel.key
                                    }
                            }
                    }

                let same, _ = ClientPanelTestFixture.routeFocused "Left" b
                Expect.equal same.groupQuestion b.groupQuestion "Left inside the answer editor moves only the cursor"

                let remote =
                    note
                        (ServerFrame.Event(
                            HostEvent.GroupUpdated
                                { snapshot with
                                    members = [ { alpha with question = None }; bravo ]
                                }
                        ))
                        same

                let text =
                    ClientEditors.text (EditorKey.GroupAnswer("group", bravo.session_id, "shared")) "" remote

                Expect.equal text "Bravo text" "remote settlement only removes Alpha"

                Expect.isFalse
                    (remote.activeGroup.Value.answerOptions.ContainsKey(alpha.session_id, "shared"))
                    "Alpha choice is settled"

                let closed, effects = act ClientAction.Escape remote
                Expect.isNone closed.panel "Esc closes the dock"
                Expect.isEmpty (sends effects) "Esc never cancels the member turn"
        ]

let tests = testList "client groups" (existingTests @ [ workspaceAndCockpit ])
