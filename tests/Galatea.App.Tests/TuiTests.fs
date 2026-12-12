module Galatea.App.TuiTests

open Galatea.Core
open Galatea.App.Fixtures
open System
open System.IO
open System.Diagnostics
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Tui
open Galatea.App.Backend
open Galatea.App.Transport
open Galatea.App.ClientTestFixture

let private recordOnly record : HistoryTarget = { record = record; entry = None }

let private modelPickerWithoutEffort state =
    let settings = SettingsFixtures.defaults

    state
    |> PanelRouter.openPanel (PanelRouter.tryCreate PanelKind.ModelPicker "" |> Option.get)
    |> QueryResponseFixtures.configured settings
    |> ClientState.cacheModels
        (Some settings)
        "openai"
        [
            {
                slug = "gpt-5.4-mini"
                display_name = "GPT-5.4 mini"
                reasoning_levels = Some []
                context_window = None
                default_reasoning_level = None
            }
        ]

let private exchange (connection: IClientConnection) maximumBytes json (cancellation: CancellationToken) =
    task {
        match Protocol.decode maximumBytes json with
        | Error problem -> return Ok(Protocol.encode (ServerFrame.Problem problem))
        | Ok request ->
            use stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            let sending = connection.Send(request, cancellation)

            let receiving =
                task {
                    let mutable answer = None

                    while answer.IsNone do
                        let! notification = connection.Read stop.Token

                        match notification with
                        | None -> answer <- Some(Error "Disconnected before response.")
                        | Some(Error detail) -> answer <- Some(Error detail.text)
                        | Some(Ok notification) ->
                            let id =
                                match notification with
                                | ServerFrame.Reply(id, HostReply.Accepted(_, _, _, _))
                                | ServerFrame.Reply(id, HostReply.Sessions(_))
                                | ServerFrame.Reply(id, HostReply.Capabilities(_))
                                | ServerFrame.Reply(id, HostReply.Renamed(_))
                                | ServerFrame.Reply(id, HostReply.History(_, _)) -> Some id
                                | ServerFrame.Problem problem -> problem.id
                                | _ -> None

                            if id = Some(Request.id request) then
                                answer <- Some(Ok(Protocol.encode notification))

                    return answer.Value
                }

            try
                let! sent = sending

                match sent with
                | Error problem -> return Ok(Protocol.encode (ServerFrame.Problem problem))
                | Ok() -> return! receiving
            finally
                stop.Cancel()
    }

let private session =
    { QueryResponseFixtures.snapshot "s" with
        selector = "main"
        binding.model = "echo"
        binding.reasoning_effort = Some "high"
        workspace = WorkspaceSnapshot.Dir("/tmp", WorkspaceAccess.ReadWrite)
        budget_limit = Some 100L
        tokens_charged = 3L
        context.estimated_tokens = Some 20L
    }

let private call state _observation sequence =
    {
        session = "s"
        reference = CallRef.Call "turn"
        target = CallTargetView.Model
        state = state
        sequence = sequence

        arguments = None
        result = None
        summary = None
        facts = None
        awaitingApproval = false
        problem = None
    }

let private rename title state =
    let opened, _ = act (ClientAction.OpenPanel PanelKind.Rename) state
    let scope = opened.panel.Value.scope

    let edit =
        ClientAction.PanelMessage(scope, PanelMsg.Rename(RenameMsg.Edit(Galatea.Terminal.TextEditor title)))

    let edited, _ = act edit opened
    act (ClientAction.PanelGesture(scope, [ ClientAction.RenameSession ])) edited

let private sentMessage effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(Request.Message message) -> Some message
        | _ -> None)

let private sentHistoryRead effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(HistoryRequest(_, body)) -> Some body
        | _ -> None)

let private sentSettings effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(SettingsRequest(id, body)) -> Some(id, body)
        | _ -> None)

let private projectDefaults (workdir: string) (model: string) (effort: string) =
    let saved =
        TestJson.objectValue [ "model", box "global"; "reasoning_effort", box "low" ]

    let project =
        TestJson.objectValue
            [
                "provider", box "openai"
                "workdir", box workdir
                "model", box model
                "reasoning_effort", box effort
            ]

    TestJson.objectValue [ "saved", box saved; "project", box project ]

let tests =
    testList
        "terminal client"
        [
            testList
                "unit"
                [
                    testCase "tool rows come from model tool calls, never from the model step itself"
                    <| fun () ->
                        for name in [ "model"; "compact"; "reply" ] do
                            let initial = ClientState.create "/tmp" "main"

                            let receive notification state =
                                ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

                            let updated =
                                initial
                                |> receive (ServerFrame.Event(HostEvent.Session session))
                                |> receive (ServerFrame.Event(HostEvent.Delta("s", Some "input", false, "working")))
                                |> receive (
                                    ServerFrame.Event(
                                        HostEvent.Message(
                                            HistoryResponseFixtures.assistant
                                                "s"
                                                "a1"
                                                (Some "input")
                                                2L
                                                ""
                                                [ HistoryResponseFixtures.call "c1" name "{}" ]
                                        )
                                    )
                                )

                            let items = updated.conversations["main"].items
                            Expect.isTrue (items.ContainsKey "call:a1/c1") ("a tool named " + name + " has a row")

                            Expect.equal
                                (items |> Map.filter (fun _ item -> item.kind = ItemKind.Tool) |> Map.count)
                                1
                                "the model step has no tool row"
                    testCase "rename uses the selected Session ID and preserves Unicode title"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "random-selector"

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Event(
                                        HostEvent.Session
                                            { session with
                                                selector = "random-selector"
                                            }
                                    )
                                ))
                                initial

                        let pending, effects = rename "中文标题 🌟" bound

                        let request =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Rename(id, body)) -> Some(id, body)
                                | _ -> None)

                        let id, body = request
                        Expect.equal body.session_id "s" "route by ID"
                        Expect.equal body.title "中文标题 🌟" "preserve Unicode"

                        let renameEntry =
                            CommandRegistry.registry
                            |> List.find (fun entry -> entry.action = ClientAction.OpenPanel PanelKind.Rename)

                        Expect.equal renameEntry.name "rename" "registry advertises rename panel"

                        let wire = ClientProtocol.encode (Request.Rename(id, body))

                        match Protocol.decode 4096 wire with
                        | Ok(Request.Rename(decodedId, decodedBody)) ->
                            Expect.equal decodedId id "request ID survives wire"
                            Expect.equal decodedBody.title "中文标题 🌟" "wire keeps Unicode"
                        | other -> failtestf "Unexpected decoded request: %O" other

                        let confirmed, receiptEffects =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Renamed("s"))))
                                pending

                        Expect.isFalse (confirmed.pending.ContainsKey id) "receipt clears pending request"
                        Expect.equal confirmed.notice (Some "Session renamed.") "receipt is visible"

                        Expect.isEmpty receiptEffects "rename receipt performs no I/O effect"

                        Expect.equal
                            (SessionDisplay.snapshot (confirmed.sessions.detail "s").Value)
                            "New session"
                            "title waits for Session update"

                        let refreshed, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Event(
                                        HostEvent.Session
                                            { session with
                                                selector = "random-selector"
                                                title = Some "中文标题 🌟"
                                            }
                                    )
                                ))
                                confirmed

                        Expect.equal
                            (SessionDisplay.snapshot (refreshed.sessions.detail "s").Value)
                            "中文标题 🌟"
                            "notification updates title"
                    testCase "rename refusal keeps the title and reports the error"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Event(HostEvent.Session { session with title = Some "Before" })
                                ))
                                initial

                        let pending, effects = rename "After" bound

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send request -> Some(Request.id request)
                                | _ -> None)

                        let refused, retry =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request id
                                            code = ProblemCode.Refused
                                            text = "rename refused"
                                        }
                                ))
                                pending

                        Expect.isEmpty retry "rename is never automatically retried"
                        Expect.equal refused.notice (Some "rename refused") "error is visible"

                        Expect.equal
                            (SessionDisplay.snapshot (refused.sessions.detail "s").Value)
                            "Before"
                            "failed rename does not change title"
                    testCase "session display falls back to preview then generic label"
                    <| fun _ ->
                        Expect.equal
                            (SessionDisplay.snapshot
                                { session with
                                    title = Some " 题目 "
                                    preview = "Other"
                                })
                            "题目"
                            "title wins"

                        Expect.equal
                            (SessionDisplay.snapshot
                                { session with
                                    title = None
                                    preview = "Brief excerpt"
                                })
                            "Brief excerpt"
                            "preview follows"

                        Expect.equal
                            (SessionDisplay.snapshot
                                { session with
                                    title = Some " "
                                    preview = ""
                                })
                            "New session"
                            "empty values are generic"

                        let listed =
                            TestJson.element (
                                TestJson.objectValue
                                    [ "title", box ("日程"); "preview", box ("Other"); "selector", box ("random") ]
                            )

                        Expect.equal
                            (SessionDisplay.listed (QueryResponseFixtures.entry listed))
                            "日程"
                            "list uses same display rule"
                    testCase "new Session queues later messages until the first admission"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp/chosen" "main"

                        let first, effects =
                            ClientDrafts.beginMessage initial.selected "one" "first" MessageOrigin.Composer initial

                        Expect.isNone (Message.sessionId (sentMessage effects)) "first admission creates the Session"

                        Expect.equal
                            first.conversations["main"].items["pending:one"].state
                            ItemState.Sending
                            "message is visibly pending"

                        let second, effects =
                            ClientDrafts.beginMessage first.selected "two" "second" MessageOrigin.Composer first

                        Expect.isEmpty effects "dependent message waits"
                        Expect.equal second.conversations["main"].queued.Length 1 "queued content retained"

                        let admitted, effects =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        "one",
                                        HostReply.Accepted(
                                            AdmissionKind.Message,
                                            (SessionTarget.ofSelector "main"),
                                            "input",
                                            1L
                                        )
                                    )
                                ))
                                second

                        let sent = sentMessage effects
                        Expect.equal sent.id "two" "same message identity"

                        Expect.equal
                            (Message.sessionId sent)
                            (Some(SessionTarget.ofSelector "main"))
                            "explicit Session identity after admission"

                        Expect.isNone (Message.workdir sent) "creation-only workdir is omitted"
                        Expect.isEmpty admitted.conversations["main"].queued "queue drained once"

                        Expect.isFalse
                            (admitted.conversations["main"].items.ContainsKey "pending:one")
                            "accepted indicator is removed"

                        Expect.equal
                            admitted.conversations["main"].items["input:input"].label
                            "You"
                            "accepted message has no permanent sending label"

                        Expect.equal
                            admitted.conversations["main"].items["input:input"].state
                            ItemState.Complete
                            "accepted message is settled"
                    testCase "rejected first admission restores dependent drafts without later delivery"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp/chosen" "main"

                        let first, effects =
                            ClientDrafts.beginMessage initial.selected "one" "first" MessageOrigin.Composer initial

                        Expect.equal (sentMessage effects).text "first" "admission carries the draft"

                        let waiting, _ =
                            ClientDrafts.beginMessage first.selected "two" "second" MessageOrigin.Composer first

                        let refused, effects =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request "one"
                                            code = ProblemCode.Refused
                                            text = "refused"
                                        }
                                ))
                                waiting

                        Expect.isEmpty effects "draft recovery is a state transition"

                        Expect.equal
                            (ClientState.composerEditor refused).Text
                            "second"
                            "the latest prompt returns to the empty composer"

                        Expect.equal
                            ((refused.recoveredDrafts |> List.find (fst >> (=) "one") |> snd).editor.Text)
                            "first"
                            "the earlier prompt remains available in Alerts"

                        Expect.isEmpty refused.conversations["main"].queued "dependent request cannot send later"

                        Expect.isFalse
                            ((ClientState.conversation refused).items.ContainsKey "pending:one")
                            "rejected pending row is removed"

                        let _, late =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply("one", HostReply.Accepted(AdmissionKind.Message, "s", "i", 1L))
                                ))
                                refused

                        Expect.isEmpty late "stale receipt has no effect"
                    testCase "disconnect restores once and retry uses the original request identity"
                    <| fun _ ->
                        let hello = { instance = "one"; storeId = "store" }

                        let initial =
                            { ClientState.create "/tmp" "main" with
                                host = Some hello
                            }

                        let pending, _ =
                            ClientDrafts.beginMessage initial.selected "one" "first" MessageOrigin.Composer initial

                        let disconnected, firstEffects =
                            (ClientTransition.update 0L) (ClientEvent.Disconnected "lost") pending

                        Expect.isEmpty firstEffects "draft recovery is a state transition"

                        Expect.equal
                            (ClientState.composerEditor disconnected).Text
                            "first"
                            "the uncertain prompt returns to the empty composer"

                        Expect.isTrue (disconnected.pending.ContainsKey "one") "uncertain request retained"

                        let repeated, secondEffects =
                            (ClientTransition.update 0L) (ClientEvent.Disconnected "again") disconnected

                        Expect.isEmpty secondEffects "no repeated draft restoration"

                        let reconnected, effects =
                            (ClientTransition.update 0L) ClientEvent.Reconnected repeated

                        Expect.isEmpty effects "reconnect never resends an unconfirmed message"
                        let _, retry = act (ClientAction.RetryPending "one") reconnected
                        Expect.equal (sentMessage retry).id "one" "explicit retry reuses deduplication identity"

                        Expect.equal
                            (sentMessage retry).command
                            (Some { storeId = "store"; commandId = "one" })
                            "original store"

                        let restored =
                            { reconnected with
                                host =
                                    Some
                                        {
                                            instance = "new"
                                            storeId = "restored"
                                        }
                            }

                        let retained, effects = act (ClientAction.RetryPending "one") restored
                        Expect.isEmpty effects "no replay on a restored store"
                        Expect.isTrue (retained.pending.ContainsKey "one") "original admission remains unknown"
                    testCase "message sends during active execution without interrupting it"
                    <| fun _ ->
                        let running =
                            { session with
                                state = SessionRunState.Running
                            }

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session running)))
                                (ClientState.create "/tmp" "main")

                        let pending, effects =
                            ClientDrafts.beginMessage
                                bound.selected
                                "while-running"
                                "next request"
                                MessageOrigin.Composer
                                bound

                        Expect.equal effects.Length 1 "send emits one effect"

                        let message = sentMessage effects
                        Expect.equal (Message.sessionId message) (Some "s") "new message targets the active Session"
                        Expect.equal message.text "next request" "message remains available to the next model request"

                        Expect.equal
                            pending.conversations["main"].items["pending:while-running"].state
                            ItemState.Sending
                            "message stays pending until admission"

                        let accepted, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        "while-running",
                                        HostReply.Accepted(AdmissionKind.Message, "s", "next-input", 2L)
                                    )
                                ))
                                pending

                        Expect.isFalse
                            (accepted.conversations["main"].items.ContainsKey "pending:while-running")
                            "admission removes the pending indicator"

                        Expect.equal
                            accepted.conversations["main"].items["input:next-input"].text
                            "next request"
                            "accepted content remains visible"

                        Expect.equal
                            (accepted.sessions.detail "s").Value.state
                            SessionRunState.Running
                            "accepting a message does not interrupt the active work"
                    testCase "one shell action owns a noninteractive effect and shares capture completeness once"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"
                        let running, effects = Composer.runShell "run" "printf done" initial

                        match effects with
                        | [ ClientEffect.RunShell(target, id, directory, command, share) ] ->
                            Expect.equal
                                (target, id, directory, command, share)
                                ("main", "run", "/tmp", "printf done", true)
                                "one noninteractive shell effect"
                        | other -> failtestf "Expected one shell effect, got %O" other

                        Expect.equal (ClientState.conversation running).shellRunning (Some "run") "command is active"

                        let result =
                            {
                                command = "printf done"
                                directory = "/tmp"
                                stdout = "done"
                                stderr = ""
                                exitCode = Some 0
                                interrupted = false
                                truncated = true
                                captured = true
                                screenOmitted = true
                                partial = true
                                problem = None
                            }

                        let finished, effects =
                            (ClientTransition.update 0L)
                                (ClientEvent.ShellFinished("main", "run", true, result))
                                running

                        let sent = sentMessage effects
                        Expect.isTrue sent.context_only "a shell result does not wake the model"
                        Expect.stringContains sent.text "Directory: /tmp" "shared body retains the execution directory"
                        Expect.stringContains sent.text "done" "ordinary output remains shareable"

                        for marker in
                            [
                                "[Screen-control output omitted]"
                                "[Command output capture partial]"
                                "[Output capture limit reached]"
                            ] do
                            Expect.equal
                                (sent.text.Split(marker, StringSplitOptions.None).Length)
                                2
                                (marker + " appears once")

                        let metadata = finished.conversations["main"].items["shell:run"].shell.Value

                        use submitted = JsonDocument.Parse(ClientProtocol.encode (Request.Message sent))

                        Expect.isFalse
                            (fst (submitted.RootElement.TryGetProperty "capture"))
                            "capture metadata stays local"

                        match metadata with
                        | ShellMetadata.Completed capture ->
                            Expect.contains
                                capture.warnings
                                "Screen-control output omitted"
                                "screen omission is displayed"

                            Expect.contains capture.warnings "Output capture partial" "partial capture is displayed"
                        | _ -> failtest "expected local shell metadata"

                        Expect.stringContains
                            (finished.conversations["main"].items["shell:run"].text)
                            "done"
                            "local result remains readable"
                    testCase "history refresh retains the older page cursor"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                initial

                        let request, effects = act (ClientAction.LoadHistory(None, None)) bound
                        let payload = sentHistoryRead effects
                        Expect.equal (TestJson.fieldText "session" payload) "s" "recall targets explicit Session"
                        Expect.isNone (TestJson.tryField "selector" payload) "recall does not send selector field"
                        use page = JsonDocument.Parse "{\"entries\":[],\"cursor\":\"older\"}"

                        let firstId =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                                | _ -> None)

                        let loaded, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (firstId, page.RootElement)
                                ))
                                request

                        let refresh, effects = act (ClientAction.LoadHistory(None, None)) loaded

                        let refreshId =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                                | _ -> None)

                        use newest = JsonDocument.Parse "{\"entries\":[]}"

                        let refreshed, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (refreshId, newest.RootElement)
                                ))
                                refresh

                        Expect.equal
                            (ClientState.conversation refreshed).cursor
                            (Some "older")
                            "refresh keeps paging cursor"

                        let paging, effects = act (ClientAction.LoadHistory(Some "older", None)) refreshed

                        let pageId =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                                | _ -> None)

                        let exhausted, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (pageId, newest.RootElement)
                                ))
                                paging

                        Expect.isNone
                            (ClientState.conversation exhausted).cursor
                            "explicit page load may exhaust cursor"
                    testCase "workdir binding changes preserve reasoning effort"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"
                        let chosen, _ = act (ClientAction.SetBinding(None, None, Some "high")) initial
                        let changed, _ = act (ClientAction.SetBinding(Some "/project", None, None)) chosen

                        Expect.equal (QueryResponseFixtures.effort changed) (Some "high") "local choice remains"

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                changed

                        let _, effects = act (ClientAction.SetBinding(Some "/other", None, None)) bound

                        let payload =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(ControlRequest(_, body)) -> Some body
                                | _ -> None)

                        Expect.isNone (TestJson.tryField "reasoning_effort" payload) "omitted override stays omitted"

                        Expect.equal
                            (TestJson.fieldText "workdir" (payload.GetProperty "change"))
                            "/other"
                            "directory updated"
                    testCase "detail queries use session_id while settings are untargeted"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                initial

                        let _, effects = act (ClientAction.OpenPanel PanelKind.Settings) bound

                        let payload =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(SettingsRequest(_, body)) -> Some body
                                | _ -> None)

                        Expect.isNone (TestJson.tryField "session_id" payload) "settings query has no Session target"

                        let _, effects = act (ClientAction.LoadHistory(None, None)) bound
                        Expect.equal (TestJson.fieldText "session" (sentHistoryRead effects)) "s" "detail uses ID"
                    testCase "permission mode toggles Default and Plan without entering Bypass"
                    <| fun () ->
                        for current, expected in
                            [
                                PermissionMode.Default, PermissionMode.Plan
                                PermissionMode.Plan, PermissionMode.Default
                                PermissionMode.Bypass, PermissionMode.Plan
                            ] do
                            let snapshot =
                                { session with
                                    binding =
                                        { session.binding with
                                            permission_mode = current
                                        }
                                }

                            let bound, _ =
                                (ClientTransition.update 0L)
                                    (ClientEvent.Received(ServerFrame.Event(HostEvent.Session snapshot)))
                                    (ClientState.create "/tmp" "main")

                            let _, effects = act ClientAction.CyclePermissionMode bound

                            match
                                effects
                                |> List.tryPick (function
                                    | ClientEffect.Send request -> Some request
                                    | _ -> None)
                            with
                            | Some(Request.Control(_, ControlRequest.Bind(owner, change))) ->
                                Expect.equal owner "s" "the selected Session is bound"
                                Expect.equal change.permission_mode (Some expected) "next mode"
                                Expect.isNone change.model "only the mode changes"
                            | other -> failtestf "expected a bind control, got %O" other

                    testCase "/plan toggles draft and bound Session modes back to Default"
                    <| fun () ->
                        let draft = ClientState.create "/tmp" "main"
                        let plan, _ = act ClientAction.TogglePlanMode draft
                        Expect.equal (ClientState.permissionMode None plan) PermissionMode.Plan "unbound Plan"

                        let restored, _ = act ClientAction.TogglePlanMode plan

                        Expect.equal
                            (ClientState.permissionMode None restored)
                            PermissionMode.Default
                            "draft returns to Default"

                        let bound, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                draft

                        let entering, effects = act ClientAction.TogglePlanMode bound

                        let binding effects =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Control(_, ControlRequest.Bind(_, change))) ->
                                    change.permission_mode
                                | _ -> None)

                        Expect.equal (binding effects) PermissionMode.Plan "bound Plan request"

                        let snapshot =
                            { session with
                                binding =
                                    { session.binding with
                                        permission_mode = PermissionMode.Plan
                                    }
                            }

                        let plan, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session snapshot)))
                                entering

                        let _, effects = act ClientAction.TogglePlanMode plan
                        Expect.equal (binding effects) PermissionMode.Default "bound Session returns to Default"

                    testCase "/plan preserves the configured Ask policy"
                    <| fun () ->
                        let settings =
                            { SettingsFixtures.defaults with
                                config.permissions =
                                    Some
                                        { PermissionsDto.empty with
                                            mode = Some PermissionMode.Default
                                            escalation = Some EscalationPolicy.Ask
                                        }
                            }

                        let plan =
                            ClientState.create "/tmp" "main"
                            |> QueryResponseFixtures.configured settings
                            |> ClientConversations.change
                                "main"
                                (ConversationState.setup
                                    { SessionSetup.empty with
                                        permission_mode = Some PermissionMode.Plan
                                    })

                        Expect.equal
                            (ClientState.escalation None plan)
                            EscalationPolicy.Ask
                            "policy remains independent"

                        let restored, _ = act ClientAction.TogglePlanMode plan

                        Expect.equal (ClientState.permissionMode None restored) PermissionMode.Default "configured mode"

                        Expect.equal restored.feedback.transient (Some "Permission mode: default.") "feedback"

                    testCase "/plan exits an explicit or configured Bypass through Default"
                    <| fun () ->
                        let receive snapshot state =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session snapshot)))
                                state
                            |> fst

                        let withMode mode =
                            { session with
                                binding =
                                    { session.binding with
                                        permission_mode = mode
                                    }
                            }

                        let bypass =
                            ClientState.create "/tmp" "main" |> receive (withMode PermissionMode.Bypass)

                        let entering, _ = act ClientAction.TogglePlanMode bypass

                        let plan = receive (withMode PermissionMode.Plan) entering
                        let _, effects = act ClientAction.TogglePlanMode plan

                        let left =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Control(_, ControlRequest.Bind(_, binding))) ->
                                    binding.permission_mode
                                | _ -> None)

                        Expect.equal left PermissionMode.Default "leave Plan in Default"

                    testCase "a changed Session permission mode is confirmed with a typed draft"
                    <| fun () ->
                        let receive notification state =
                            ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

                        let bound =
                            ClientState.create "/tmp" "main"
                            |> receive (ServerFrame.Event(HostEvent.Session session))

                        let typed, _ =
                            act
                                (ClientAction.SetEditor(
                                    EditorKey.Message "main",
                                    Galatea.Terminal.TextEditor("still typing")
                                ))
                                bound

                        let requesting, effects = act ClientAction.CyclePermissionMode typed

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Control(id, ControlRequest.Bind _)) -> Some id
                                | _ -> None)

                        let snapshot =
                            { session with
                                binding =
                                    { session.binding with
                                        permission_mode = PermissionMode.Plan
                                    }
                            }

                        let observed = requesting |> receive (ServerFrame.Event(HostEvent.Session snapshot))
                        Expect.isTrue (observed.pending.ContainsKey id) "binding awaits acceptance"

                        Expect.equal
                            observed.feedback.transient
                            (Some "Permission mode: plan.")
                            "the change is reported"

                        let accepted =
                            observed
                            |> receive (
                                ServerFrame.Reply(
                                    id,
                                    HostReply.Accepted(AdmissionKind.Control, session.session, "control-" + id, 0L)
                                )
                            )

                        Expect.isFalse (accepted.pending.ContainsKey id) "acceptance removes the pending binding"

                        Expect.equal
                            (ClientState.composerEditor accepted).Text
                            "still typing"
                            "acceptance keeps the draft"

                        Expect.stringContains
                            (BottomChrome.supporting 120 accepted).context
                            "Permission mode: plan."
                            "footer confirms the permission mode with a draft"

                    testCase "typed binding controls preserve omitted set and cleared effort"
                    <| fun () ->
                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                (ClientState.create "/tmp" "main")

                        let picker = modelPickerWithoutEffort bound

                        for start, action, model, effort in
                            [
                                bound, ClientAction.SetBinding(None, Some "next", None), Some "next", None
                                bound, ClientAction.SetBinding(None, None, Some "high"), None, Some(Some "high")
                                picker,
                                ClientAction.ModelPicker(ModelPickerAction.ApplyProvider(Some "openai", "gpt-5.4-mini")),
                                Some "gpt-5.4-mini",
                                Some None
                            ] do
                            let _, effects = act action start

                            let request =
                                effects
                                |> List.pick (function
                                    | ClientEffect.Send request -> Some request
                                    | _ -> None)

                            match request with
                            | Request.Control(_, ControlRequest.Bind(owner, change)) ->
                                Expect.equal owner "s" "control uses the established Session identity"
                                Expect.equal change.model model "unrelated model choice is omitted"

                                Expect.equal
                                    change.reasoning_effort
                                    (Change.ofOverride effort)
                                    "clear remains distinct from omission"

                                Expect.equal
                                    (request
                                     |> ClientProtocol.encode
                                     |> Protocol.decode ClientLimits.maxObjectUtf8Bytes)
                                    (Ok request)
                                    "wire encoding preserves the typed control"
                            | _ -> failtest "Expected a typed binding control."

                    testCase "accepted panel control settles independently of the shared settings read"
                    <| fun _ ->
                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                (ClientState.create "/tmp" "main")

                        let opened, _ = act (ClientAction.OpenPanel PanelKind.Settings) bound
                        let readId = (PanelRouter.activeRequest opened opened.panel.Value).Value

                        let requesting, effects =
                            ClientState.sendControlRequest
                                (Some opened.panel.Value.scope)
                                (ControlRequest.Bind(
                                    "s",
                                    { BindingRequest.empty with
                                        tools = Some [ "open" ]
                                    }
                                ))
                                opened

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send request -> Some(Request.id request)
                                | _ -> None)

                        Expect.equal
                            (PanelRouter.activeRequest requesting requesting.panel.Value)
                            (Some id)
                            "settings shows pending admission"

                        let accepted, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.Accepted(AdmissionKind.Control, "s", "control-input", 9L)
                                    )
                                ))
                                requesting

                        Expect.isFalse (accepted.pending.ContainsKey id) "admission retires the panel control"

                        Expect.equal
                            (PanelRouter.activeRequest accepted accepted.panel.Value)
                            (Some readId)
                            "the shared settings read remains in flight"

                        Expect.equal
                            (accepted.sessions.detail "s").Value.binding
                            session.binding
                            "receipt does not invent a resulting binding"

                        let loaded, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(readId, HostReply.Settings(SettingsFixtures.defaults))
                                ))
                                accepted

                        Expect.isNone (PanelRouter.activeRequest loaded loaded.panel.Value) "the shared read settles"
                    testCase "saved settings seed only unbound choices"
                    <| fun _ ->
                        let state = ClientState.create "/tmp" "main"

                        let loading, reads = ClientTransition.update 0L ClientEvent.LoadConfiguration state

                        let awaiting, effects =
                            act (ClientAction.SetBinding(None, Some "personal", None)) loading

                        Expect.isEmpty effects "changing the draft model does not read configuration"
                        let id, _ = sentSettings reads

                        use response =
                            JsonDocument.Parse "{\"saved\":{\"model\":\"later\",\"reasoning_effort\":\"medium\"}}"

                        let learned, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.Settings(SettingsFixtures.snapshot response.RootElement)
                                    )
                                ))
                                awaiting

                        Expect.equal (QueryResponseFixtures.model learned) (Some "personal") "user choice remains"

                        Expect.equal
                            (QueryResponseFixtures.effort learned)
                            (Some "medium")
                            "missing choice uses saved defaults"

                        let fresh, _ = act (ClientAction.NewSession "another") learned

                        Expect.equal (QueryResponseFixtures.model fresh) (Some "later") "new draft uses the saved model"

                        Expect.equal
                            (QueryResponseFixtures.effort fresh)
                            (Some "medium")
                            "new effort uses the saved default"
                    testCase "project defaults are displayed without becoming explicit first-message overrides"
                    <| fun _ ->
                        let initial = ClientState.create "/project" "main"

                        let loading, effects =
                            ClientTransition.update 0L ClientEvent.LoadConfiguration initial

                        let id, request = sentSettings effects

                        Expect.equal
                            (TestJson.fieldText "workdir" request)
                            "/project"
                            "query names this draft directory"

                        let _, effects =
                            ClientDrafts.beginMessage
                                loading.selected
                                "before-defaults"
                                "hello"
                                MessageOrigin.Composer
                                loading

                        let before = sentMessage effects
                        Expect.isNone (Message.model before) "first message need not wait for model defaults"
                        Expect.isNone (Message.reasoningEffort before) "first message need not wait for effort defaults"

                        let loaded, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.Settings(
                                            SettingsFixtures.snapshot (
                                                projectDefaults "/project" "project-model" "high"
                                            )
                                        )
                                    )
                                ))
                                loading

                        Expect.equal
                            (QueryResponseFixtures.model loaded)
                            (Some "project-model")
                            "project model is shown"

                        Expect.equal (QueryResponseFixtures.effort loaded) (Some "high") "project effort is shown"

                        Expect.equal
                            loaded.conversationDefaults.Value.saved.Value.model
                            "global"
                            "the global model remains available"

                        let _, effects =
                            ClientDrafts.beginMessage
                                loaded.selected
                                "after-defaults"
                                "hello"
                                MessageOrigin.Composer
                                loaded

                        let after = sentMessage effects
                        Expect.isNone (Message.model after) "automatic model is resolved by the backend at admission"

                        Expect.isNone
                            (Message.reasoningEffort after)
                            "automatic effort is resolved by the backend at admission"
                    testCase "directory changes refresh automatic defaults and preserve explicit choices"
                    <| fun _ ->
                        let initial = ClientState.create "/first" "main"

                        let loading, effects =
                            ClientTransition.update 0L ClientEvent.LoadConfiguration initial

                        let id, _ = sentSettings effects

                        let loaded, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.Settings(
                                            SettingsFixtures.snapshot (projectDefaults "/first" "first-model" "medium")
                                        )
                                    )
                                ))
                                loading

                        let chosen, _ =
                            act (ClientAction.SetBinding(None, Some "personal-model", None)) loaded

                        let moved, effects =
                            act (ClientAction.SetBinding(Some "/second", None, None)) chosen

                        let id, request = sentSettings effects

                        Expect.equal
                            (TestJson.fieldText "workdir" request)
                            "/second"
                            "new directory receives its own query"

                        Expect.equal
                            (QueryResponseFixtures.model moved)
                            (Some "personal-model")
                            "explicit model survives directory change"

                        Expect.isNone
                            (QueryResponseFixtures.effort moved)
                            "old automatic effort is cleared while loading"

                        let refreshed, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.Settings(
                                            SettingsFixtures.snapshot (projectDefaults "/second" "second-model" "high")
                                        )
                                    )
                                ))
                                moved

                        Expect.equal
                            (QueryResponseFixtures.model refreshed)
                            (Some "personal-model")
                            "query preserves explicit model"

                        Expect.equal
                            (QueryResponseFixtures.effort refreshed)
                            (Some "high")
                            "query refreshes automatic effort"

                        let explicit, _ = act (ClientAction.SetBinding(None, None, Some "max")) refreshed

                        let _, effects =
                            ClientDrafts.beginMessage
                                explicit.selected
                                "explicit"
                                "hello"
                                MessageOrigin.Composer
                                explicit

                        let message = sentMessage effects

                        Expect.equal
                            (Message.model message)
                            (Some "personal-model")
                            "first message carries explicit model"

                        Expect.equal
                            (Message.reasoningEffort message)
                            (Some "max")
                            "first message carries explicit effort"

                        let picker = modelPickerWithoutEffort explicit

                        let cleared, _ =
                            act
                                (ClientAction.ModelPicker(
                                    ModelPickerAction.ApplyProvider(Some "openai", "gpt-5.4-mini")
                                ))
                                picker

                        Expect.isNone (QueryResponseFixtures.effort cleared) "non-reasoning model clears project effort"

                        let _, effects =
                            ClientDrafts.beginMessage cleared.selected "reset" "hello" MessageOrigin.Composer cleared

                        match (sentMessage effects).target with
                        | MessageTarget.Selector(_, setup) ->
                            Expect.equal
                                setup.reasoning_effort
                                (Galatea.Protocol.Change.Clear)
                                "explicit null suppresses inheritance at admission"
                        | _ -> failtest "Expected draft selector"
                    testCase "the active draft keeps its defaults across late directory replies"
                    <| fun _ ->
                        let load state =
                            ClientTransition.update 0L ClientEvent.LoadConfiguration state

                        let receive frame state =
                            ClientTransition.update 0L (ClientEvent.Received frame) state |> fst

                        let configure id workdir model state =
                            let snapshot = SettingsFixtures.snapshot (projectDefaults workdir model "high")
                            receive (ServerFrame.Reply(id, HostReply.Settings(snapshot))) state

                        let loading, effects = ClientState.create "/first" "main" |> load
                        let firstId, _ = sentSettings effects
                        let second, _ = act (ClientAction.SetBinding(Some "/second", None, None)) loading
                        let back, effects = act (ClientAction.SetBinding(Some "/first", None, None)) second
                        let latestId, _ = sentSettings effects
                        let latest = configure latestId "/first" "latest-model" back
                        let stale = configure firstId "/first" "old-model" latest

                        Expect.equal
                            (QueryResponseFixtures.model stale)
                            (Some "latest-model")
                            "newest same-directory reply wins"

                        let loading, effects = load stale
                        let mainId, _ = sentSettings effects
                        let other, _ = act (ClientAction.NewSession "other") loading
                        let other, effects = act (ClientAction.SetBinding(Some "/third", None, None)) other
                        let otherId, _ = sentSettings effects

                        let receivingOther = configure mainId "/first" "background-main" other
                        Expect.equal receivingOther.selected "other" "reply leaves the other draft selected"

                        Expect.isNone
                            (QueryResponseFixtures.model receivingOther)
                            "the other draft waits for its directory"

                        let main, _ = act (ClientAction.SelectSession "main") receivingOther
                        let background = configure otherId "/third" "third-model" main

                        Expect.equal
                            (QueryResponseFixtures.model background)
                            (Some "latest-model")
                            "late reply keeps the active preview"

                        Expect.isFalse (background.pending.ContainsKey otherId) "the background request retires"

                        let refused =
                            receive
                                (ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request otherId
                                        code = ProblemCode.Refused
                                        text = "Invalid project configuration."
                                    })
                                main

                        Expect.equal
                            (QueryResponseFixtures.model refused)
                            (Some "latest-model")
                            "late refusal keeps the active preview"

                        let returningOther, effects = act (ClientAction.SelectSession "other") background
                        let newOtherId, request = sentSettings effects

                        Expect.equal
                            (TestJson.fieldText "workdir" request)
                            "/third"
                            "returning reads its directory again"

                        let otherLoaded = configure newOtherId "/third" "third-model" returningOther

                        Expect.equal
                            (QueryResponseFixtures.model otherLoaded)
                            (Some "third-model")
                            "the foreground reply is used"

                        let returningMain, effects = act (ClientAction.SelectSession "main") otherLoaded
                        let _, request = sentSettings effects

                        Expect.equal
                            (TestJson.fieldText "workdir" request)
                            "/first"
                            "returning reads the displaced preview"

                        Expect.isNone
                            (QueryResponseFixtures.model returningMain)
                            "a different directory's model stays hidden"
                    testCase "defaults replies cannot rebind an admitted Session"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"

                        let loading, effects =
                            ClientTransition.update 0L ClientEvent.LoadConfiguration initial

                        let id, _ = sentSettings effects

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                loading

                        let after, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.Settings(
                                            SettingsFixtures.snapshot (projectDefaults "/tmp" "project-model" "low")
                                        )
                                    )
                                ))
                                bound

                        Expect.equal
                            (QueryResponseFixtures.model after)
                            (Some session.binding.model)
                            "saved binding remains authoritative"

                        Expect.equal
                            (QueryResponseFixtures.effort after)
                            session.binding.reasoning_effort
                            "saved effort remains authoritative"
                    testCase "failed project defaults clear automatic display values and keep explicit choices"
                    <| fun _ ->
                        let initial = ClientState.create "/project" "main"

                        let loading, effects =
                            ClientTransition.update 0L ClientEvent.LoadConfiguration initial

                        let id, _ = sentSettings effects

                        let loaded, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.Settings(
                                            SettingsFixtures.snapshot (
                                                projectDefaults "/project" "project-model" "high"
                                            )
                                        )
                                    )
                                ))
                                loading

                        let chosen, _ =
                            act (ClientAction.SetBinding(None, Some "personal-model", None)) loaded

                        let loading, effects =
                            ClientTransition.update 0L ClientEvent.LoadConfiguration chosen

                        let id, _ = sentSettings effects

                        let failed, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request id
                                            code = ProblemCode.Refused
                                            text = "Invalid project configuration."
                                        }
                                ))
                                loading

                        Expect.equal
                            (QueryResponseFixtures.model failed)
                            (Some "personal-model")
                            "explicit model remains available"

                        Expect.isNone (QueryResponseFixtures.effort failed) "failed automatic effort is unavailable"

                        Expect.equal
                            failed.notice
                            (Some "Invalid project configuration.")
                            "configuration error is visible"
                    testCase "global configuration with a null project loads without rebinding a Session"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                initial

                        let loading, effects =
                            ClientTransition.update 0L ClientEvent.LoadConfiguration bound

                        let id, request = sentSettings effects

                        Expect.isNone
                            (TestJson.tryField "workdir" request)
                            "existing Session queries global configuration"

                        use response = JsonDocument.Parse """{"saved":{"model":"global"},"project":null}"""

                        let loaded, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.Settings(SettingsFixtures.snapshot response.RootElement)
                                    )
                                ))
                                loading

                        Expect.isSome loaded.conversationDefaults "global response is retained"
                        let configuration = loaded.conversationDefaults.Value

                        Expect.equal configuration.saved.Value.model "global" "global model is available"

                        Expect.equal
                            (QueryResponseFixtures.model loaded)
                            (Some session.binding.model)
                            "existing binding is preserved"
                    testCase "history around target remains until revealed"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                initial

                        let loading, effects =
                            act (ClientAction.LoadHistory(None, Some(recordOnly (RecordId.create "record")))) bound

                        Expect.isNonEmpty effects "around request sent"

                        Expect.equal
                            (ClientState.conversation loading).reveal
                            (Some(recordOnly (RecordId.create "record")))
                            "target retained"

                        let cleared, _ = act ClientAction.JumpToLatest loading

                        Expect.isNone (ClientState.conversation cleared).reveal "reveal consumed"
                    testCase "a stored model turn completes its streamed item"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                initial

                        let streamed, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Event(HostEvent.Delta("s", Some "turn", false, "partial"))
                                ))
                                bound

                        let settled, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(HistoryResponseFixtures.reply "s" "turn" 2L "partial and done"))
                                streamed

                        let item = settled.conversations["main"].items["stream:turn"]
                        Expect.equal item.state ItemState.Complete "the stored turn completes the streamed item"
                        Expect.equal item.text "partial and done" "the stored text replaces the streamed text"
                    testCase "expanding visible reasoning never inserts raw model-call detail into the conversation"
                    <| fun _ ->
                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                (ClientState.create "/tmp" "main")

                        let streamed, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Event(HostEvent.Delta("s", Some "turn", true, "Visible summary"))
                                ))
                                bound

                        let expanded, effects =
                            act (ClientAction.ToggleDetails "stream:turn:reasoning") streamed

                        Expect.isEmpty effects "reasoning text is already present; tool detail query is inappropriate"

                        Expect.isTrue
                            (expanded.conversations["main"].expanded.Contains "stream:turn:reasoning")
                            "reasoning expands locally"

                        Expect.equal expanded.conversations["main"].items.Count 1 "no model or reply Call rows appear"
                    testCase "shared shell result keeps one display entry through admission and history"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                initial

                        let result =
                            {
                                command = "pwd"
                                directory = "/tmp"
                                stdout = "/tmp"
                                stderr = ""
                                exitCode = Some 0
                                interrupted = false
                                truncated = false
                                captured = true
                                screenOmitted = false
                                partial = false
                                problem = None
                            }

                        let sharing, effects =
                            (ClientTransition.update 0L) (ClientEvent.ShellFinished("main", "run", true, result)) bound

                        let message = sentMessage effects
                        Expect.equal message.id "shell-run" "share request tracks local command"
                        Expect.equal sharing.conversations["main"].items.Count 1 "single sharing row"

                        let projected = ClientTestFixture.initialize sharing

                        let shell =
                            projected.interaction.readers[(ReaderKey.Conversation "main")].Entries
                            |> List.find (fun entry -> entry.id = "shell:run")

                        Expect.isTrue
                            shell.complete
                            "sharing admission does not turn finished command output into a live tail"

                        let pending = sharing.pending[message.id]

                        let renamed =
                            { message with
                                id = "opaque/request · 1"
                            }

                        let sharing =
                            { sharing with
                                pending =
                                    sharing.pending
                                        .Remove(message.id)
                                        .Add(
                                            renamed.id,
                                            { pending with
                                                request = Request.Message renamed
                                            }
                                        )
                            }

                        let admitted, effects =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        renamed.id,
                                        HostReply.Accepted(AdmissionKind.Message, "s", "input-id", 2L)
                                    )
                                ))
                                sharing

                        Expect.equal admitted.conversations["main"].items.Count 1 "admission updates same row"

                        Expect.equal
                            admitted.conversations["main"].items["shell:run"].state
                            ItemState.Shared
                            "explicit origin survives an opaque request id"

                        Expect.isTrue
                            (admitted.conversations["main"].items.ContainsKey "shell:run")
                            "stable local identity"

                        let recallId =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                                | _ -> None)

                        use page =
                            JsonDocument.Parse
                                "{\"entries\":[{\"id\":\"input:input-id\",\"kind\":\"context\",\"text\":\"retained copy\",\"sequence\":2,\"state\":\"complete\"}]}"

                        let retained, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (recallId, page.RootElement)
                                ))
                                admitted

                        Expect.equal retained.conversations["main"].items.Count 1 "history merges into the same row"

                        Expect.equal
                            retained.conversations["main"].items["shell:run"].text
                            "/tmp"
                            "display body is captured output, without execution metadata"

                        let metadata = retained.conversations["main"].items["shell:run"].shell.Value

                        match metadata with
                        | ShellMetadata.Completed capture ->
                            Expect.equal
                                (capture.command, capture.outcome, capture.warnings)
                                ("pwd", Some "Exit 0", [])
                                "local execution facts remain inspectable"
                        | _ -> failtest "expected captured output"
                    testCase "reopened shell copies output separately from the shared model record"
                    <| fun _ ->
                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                (ClientState.create "/tmp" "main")

                        let result =
                            {
                                command = "printf 中文"
                                directory = "/tmp/工作"
                                stdout = "中文🙂\nUser shell: literal output"
                                stderr = "warning"
                                exitCode = Some 0
                                interrupted = false
                                truncated = false
                                captured = true
                                screenOmitted = false
                                partial = false
                                problem = None
                            }

                        let local, effects =
                            (ClientTransition.update 0L) (ClientEvent.ShellFinished("main", "run", true, result)) bound

                        let message = sentMessage effects
                        let localItem = local.conversations["main"].items["shell:run"]
                        let retainedText = message.text

                        let reopenedItem =
                            ({ localItem with
                                id = "input:retained"
                                textContent = ClientText.ofString retainedText
                                availability = Some ContentAvailability.Exact
                             }
                             |> ClientItem.kind (ItemKind.Context))

                        let view = bound.conversations["main"]

                        let reopened =
                            { bound with
                                conversations =
                                    bound.conversations.Add(
                                        "main",
                                        { view with
                                            timeline = ConversationTimeline.put reopenedItem ConversationTimeline.Empty
                                        }
                                    )
                            }

                        let _, outputEffects =
                            act (ClientAction.CopyItem(reopenedItem.id, CopyContent.ShellOutput)) reopened

                        let _, sourceEffects =
                            act (ClientAction.CopyItem(reopenedItem.id, CopyContent.Record RecordField.Text)) reopened

                        Expect.equal
                            outputEffects
                            [ ClientEffect.Copy("main", result.output) ]
                            "copy excludes model record prefix and preserves Unicode and channel labels"

                        Expect.equal
                            sourceEffects
                            [ ClientEffect.Copy("main", retainedText) ]
                            "source copy preserves the exact shared record"

                        Expect.isTrue
                            (retainedText.Contains "Directory: /tmp/工作")
                            "model context keeps execution information"

                        let _, localEffects =
                            act (ClientAction.CopyItem(localItem.id, CopyContent.ShellOutput)) local

                        Expect.equal localEffects outputEffects "live and reopened output copying agree"

                    testCase "uncaptured local shell result retains execution details without inventing output"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"

                        let result =
                            {
                                command = "top"
                                directory = "/work"
                                stdout = ""
                                stderr = ""
                                exitCode = Some 0
                                interrupted = false
                                truncated = false
                                captured = false
                                screenOmitted = false
                                partial = false
                                problem = None
                            }

                        let finished, effects =
                            (ClientTransition.update 0L)
                                (ClientEvent.ShellFinished("main", "terminal", false, result))
                                initial

                        Expect.isEmpty effects "local shell does not create a host message"

                        let item = finished.conversations["main"].items["shell:terminal"]
                        Expect.equal item.state ItemState.LocalOnly "local result is marked unshared"
                        Expect.equal item.text "" "no invented output or metadata preamble"
                        let metadata = item.shell.Value

                        match metadata with
                        | ShellMetadata.Completed { command = "top"; warnings = warnings } ->
                            Expect.contains warnings "Output was not captured" "capture state remains explicit"
                        | _ -> failtest "expected the original local shell command"
                    testCase "retained copy completes once even if the user switches Sessions"
                    <| fun _ ->
                        let initial = ClientState.create "/tmp" "main"

                        let bound, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                initial

                        let loading, effects = act (ClientAction.LoadHistory(None, None)) bound

                        let historyId =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                                | _ -> None)

                        use page =
                            JsonDocument.Parse
                                "{\"entries\":[{\"id\":\"stream:turn\",\"record\":\"observation-raw\",\"kind\":\"assistant\",\"label\":\"Assistant\",\"text\":\"preview\",\"sequence\":5,\"state\":\"complete\",\"availability\":\"chunked\",\"part_count\":1}]}"

                        let listed, background =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (historyId, page.RootElement)
                                ))
                                loading

                        let reference = HistoryPart.Saved("files/notes.txt", "", None)

                        let view = listed.conversations["main"]

                        let referenced =
                            { listed with
                                conversations =
                                    listed.conversations.Add(
                                        "main",
                                        { view with
                                            timeline =
                                                ConversationTimeline.put
                                                    { view.items["stream:turn"] with
                                                        record = Some(RecordId.create "other-record")
                                                        availability = Some ContentAvailability.Exact
                                                        parts = [ reference ]
                                                    }
                                                    view.timeline
                                        }
                                    )
                            }

                        let _, referenceEffects = act ClientAction.CopyLatest referenced

                        Expect.equal
                            (TestJson.fieldText "kind" ((sentHistoryRead referenceEffects).GetProperty("view")))
                            "record_text"
                            "an exact record containing references still requires source loading"

                        let copy = ClientAction.CopyItem("stream:turn", CopyContent.Record RecordField.Text)
                        let requesting, effects = act copy listed

                        Expect.isFalse
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Copy _ -> true
                                 | _ -> false))
                            "preview is never copied"

                        let _, repeated = act copy requesting
                        Expect.isEmpty repeated "repeated copy reuses the in-flight read"

                        let firstId, firstBody =
                            background
                            |> List.pick (function
                                | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                                | _ -> None)

                        Expect.isEmpty effects "copy reuses the transcript's in-flight read"

                        Expect.equal
                            (TestJson.fieldText "record" (firstBody.GetProperty("view")))
                            "m-turn"
                            "the read names the stored message"

                        Expect.isFalse (fst (firstBody.TryGetProperty "entry")) "display identity stays client-side"

                        Expect.equal
                            (TestJson.fieldInt64 "maximum_bytes" (firstBody.GetProperty("view").GetProperty("range")))
                            16384L
                            "backend chunk bound"

                        use chunk1 =
                            JsonDocument.Parse
                                "{\"record\":\"m-turn\",\"field\":{\"kind\":\"text\"},\"range_start\":0,\"range_end\":3,\"total_bytes\":8,\"complete\":false,\"text\":\"界\"}"

                        let partial, effects =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (firstId, chunk1.RootElement)
                                ))
                                requesting

                        let secondId, secondBody =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                                | _ -> None)

                        Expect.equal
                            (TestJson.fieldInt64 "offset" (secondBody.GetProperty("view").GetProperty("range")))
                            3L
                            "next chunk starts at byte boundary"

                        Expect.equal
                            partial.conversations["main"].items["stream:turn"].text
                            "preview"
                            "preview remains until complete"

                        use chunk2 =
                            JsonDocument.Parse
                                "{\"record\":\"m-turn\",\"field\":{\"kind\":\"text\"},\"range_start\":3,\"range_end\":8,\"total_bytes\":8,\"complete\":true,\"text\":\" done\"}"

                        let loaded, copied =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (secondId, chunk2.RootElement)
                                ))
                                partial

                        let item = loaded.conversations["main"].items["stream:turn"]
                        Expect.equal item.text "界 done" "complete text replaces preview"

                        Expect.equal
                            item.availability
                            (Some ContentAvailability.Exact)
                            "copy can distinguish completeness"

                        Expect.equal
                            copied
                            [ ClientEffect.Copy("main", "界 done") ]
                            "the original copy action completes without another click"

                        let _, duplicate =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (secondId, chunk2.RootElement)
                                ))
                                loaded

                        Expect.isEmpty duplicate "duplicate response cannot overwrite the clipboard twice"

                        let switched, _ = act (ClientAction.NewSession "elsewhere") partial

                        let elsewhere, copied =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (secondId, chunk2.RootElement)
                                ))
                                switched

                        Expect.equal
                            elsewhere.selected
                            "elsewhere"
                            "copy completion leaves the selected Session in place"

                        Expect.equal
                            copied
                            [ ClientEffect.Copy("main", "界 done") ]
                            "the pending copy survives switching Sessions"

                        let failed, failedEffects =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request secondId
                                            code = ProblemCode.Refused
                                            text = "Content is unavailable."
                                        }
                                ))
                                partial

                        Expect.isEmpty failedEffects "read failure never copies a preview"
                        Expect.isNone failed.pendingCopy "failure retires the copy intent"
                        Expect.equal failed.notice (Some "Content is unavailable.") "failure is visible"

                        let disconnected, _ =
                            (ClientTransition.update 0L) (ClientEvent.Disconnected "closed") partial

                        let _, late =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (secondId, chunk2.RootElement)
                                ))
                                disconnected

                        Expect.isEmpty late "disconnected queries cannot copy late results"

                        let replaced, immediate = act (ClientAction.Copy "selected text") partial
                        Expect.equal immediate [ ClientEffect.Copy("main", "selected text") ] "new explicit copy wins"

                        let _, lateCopy =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification "s" (secondId, chunk2.RootElement)
                                ))
                                replaced

                        Expect.isEmpty lateCopy "the old background load cannot overwrite the newer selection"
                ]
            testList
                "integration"
                [
                    testCaseTask "clients share an explicit host and disconnect preserves admitted work"
                    <| fun () ->
                        task {
                            if OperatingSystem.IsLinux() then
                                let root = TestPaths.temporaryPath "galatea-tui-open-"

                                Directory.CreateDirectory root |> ignore
                                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

                                try
                                    let directory = Path.Combine(root, "galatea")
                                    let path = directory
                                    use hostStop = new CancellationTokenSource()
                                    let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                    let finishTurn =
                                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                    let factory directory configuration cancellation =
                                        task {
                                            let! services = Fixtures.services directory configuration cancellation

                                            return
                                                services
                                                |> Result.map (fun service ->
                                                    { service with
                                                        model =
                                                            fun thinking settings ->
                                                                let echo = service.model thinking settings

                                                                {
                                                                    stream =
                                                                        fun request onDelta stop ->
                                                                            task {
                                                                                do! finishTurn.Task.WaitAsync stop

                                                                                return!
                                                                                    echo.stream request onDelta stop
                                                                            }
                                                                }
                                                    })
                                        }

                                    let host =
                                        AgentBackend.start
                                            factory
                                            directory
                                            None
                                            ignore
                                            (fun () -> ready.SetResult())
                                            hostStop.Token

                                    use _cleanup =
                                        { new IAsyncDisposable with
                                            member _.DisposeAsync() =
                                                ValueTask(
                                                    task {
                                                        hostStop.Cancel()
                                                        let! _ = host
                                                        return ()
                                                    }
                                                    :> Task
                                                )
                                        }

                                    let! awaited1 = Task.WhenAny(ready.Task, host :> Task).WaitAsync(timeout.Token)
                                    awaited1 |> ignore

                                    if host.IsCompleted then
                                        let! awaited2 = host
                                        failtestf "Host exited before clients connected: %O" (awaited2)

                                    let firstConnection =
                                        Task.Run<Result<IClientConnection, string>>(fun () ->
                                            SocketClientConnection.AttachRunning(directory, timeout.Token))

                                    let secondConnection =
                                        Task.Run<Result<IClientConnection, string>>(fun () ->
                                            SocketClientConnection.AttachRunning(directory, timeout.Token))

                                    let! connections = Task.WhenAll(firstConnection, secondConnection)

                                    let client, otherClient =
                                        connections[0] |> Result.defaultWith failtest,
                                        connections[1] |> Result.defaultWith failtest

                                    File.WriteAllText(Path.Combine(root, "attachment.txt"), "original attachment")

                                    let response =
                                        exchange
                                            client
                                            1024
                                            ((TestJson.currentFrame
                                                "{\"type\":\"request\",\"op\":\"session.message\",\"id\":\"one\",\"args\":{\"text\":\"hello\",\"attachments\":[\"attachment.txt\"],\"context_only\":false,\"target\":{\"kind\":\"selector\",\"selector\":\"main\",\"setup\":{\"workdir\":")
                                             + TestJson.text (root)
                                             + "}}}}")
                                            timeout.Token

                                    let! awaited4 = response
                                    use receipt = JsonDocument.Parse(awaited4 |> ok)

                                    Expect.equal
                                        (TestJson.operation receipt.RootElement)
                                        "session.message"
                                        "durable admission"

                                    let admittedSession =
                                        (TestJson.payload receipt.RootElement).GetProperty("session").GetString()
                                        |> Option.ofObj
                                        |> Option.defaultWith (fun () ->
                                            failtest "Admission did not return a Session ID.")

                                    let ui = ClientState.create root "main"

                                    let bound, _ =
                                        (ClientTransition.update 0L)
                                            (ClientEvent.Received(
                                                ServerFrame.Event(
                                                    HostEvent.Session
                                                        { session with
                                                            session = admittedSession
                                                            workspace =
                                                                WorkspaceSnapshot.Dir(root, WorkspaceAccess.ReadWrite)
                                                        }
                                                )
                                            ))
                                            ui

                                    let _, effects =
                                        ClientDrafts.beginMessage
                                            bound.selected
                                            "two"
                                            "again"
                                            MessageOrigin.Composer
                                            bound

                                    let message =
                                        effects
                                        |> List.pick (function
                                            | ClientEffect.Send request -> Some request
                                            | _ -> None)

                                    match message with
                                    | Request.Message value ->
                                        Expect.equal
                                            (Message.sessionId value)
                                            (Some admittedSession)
                                            "follow-up targets admitted Session"

                                        Expect.isNone (Message.workdir value) "follow-up omits creation-only directory"
                                    | other -> failtestf "Expected a message, got %O" other

                                    let second = exchange client 1024 (ClientProtocol.encode message) timeout.Token
                                    let! awaited5 = second
                                    use secondReceipt = JsonDocument.Parse(awaited5 |> ok)

                                    Expect.equal
                                        (TestJson.operation secondReceipt.RootElement)
                                        "session.message"
                                        "second message omits creation-only workdir"

                                    let history =
                                        exchange
                                            client
                                            1_048_576
                                            (ClientProtocol.encode (
                                                Request.ReadHistory(
                                                    "wire-history",
                                                    {
                                                        session = admittedSession
                                                        view =
                                                            HistoryReadView.Conversation
                                                                { ConversationQuery.empty with
                                                                    pageSize = 32
                                                                }
                                                    }
                                                )
                                            ))
                                            timeout.Token

                                    let! awaited6 = history
                                    use page = JsonDocument.Parse(awaited6 |> ok)

                                    let entries =
                                        (TestJson.payload page.RootElement)
                                            .GetProperty("items")
                                            .GetProperty("page")
                                            .GetProperty("messages")

                                    Expect.isGreaterThan
                                        (entries.GetArrayLength())
                                        0
                                        "conversation wire response contains serialized records"

                                    Expect.isTrue
                                        (entries.EnumerateArray()
                                         |> Seq.exists (fun entry ->
                                             let body = entry.GetProperty "body"

                                             TestJson.fieldText "kind" body = "input"
                                             && TestJson.fieldText "kind" (body.GetProperty "source") = "user"
                                             && (TestJson.fieldArray "parts" (body.GetProperty "content")
                                                 |> List.exists (fun part ->
                                                     TestJson.fieldText "kind" part = "text"
                                                     && TestJson.fieldText "text" part = "hello"))))
                                        "conversation wire response preserves exact admitted text part"

                                    do! client.Close().WaitAsync(timeout.Token)

                                    let! awaited8 =
                                        (exchange
                                            otherClient
                                            1024
                                            (ClientProtocol.encode (
                                                Request.Sessions("still-connected", SessionsQuery.empty)
                                            ))
                                            timeout.Token)

                                    let stillConnected = awaited8 |> ok |> ClientProtocol.readFrame 1_048_576 |> ok

                                    match stillConnected with
                                    | ServerFrame.Reply("still-connected", HostReply.Sessions(_)) -> ()
                                    | other -> failtestf "Remaining client lost the shared host: %O" other

                                    do! otherClient.Close().WaitAsync(timeout.Token)
                                    Expect.isFalse host.IsCompleted "last client exit keeps the shared host running"
                                    let! observer = SocketClientConnection.AttachRunning(directory, timeout.Token)
                                    let observer = observer |> Result.defaultWith failtest

                                    // A new client receives live summaries from registration onward.
                                    finishTurn.SetResult()

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    let mutable idle = false

                                                    while not idle do
                                                        let! awaited11 = observer.Read(timeout.Token)

                                                        match awaited11 with
                                                        | Some(Ok(ServerFrame.Event(HostEvent.SummaryUpdated {
                                                                                                                 snapshot = snapshot
                                                                                                             }))) when
                                                            snapshot.session = admittedSession
                                                            ->
                                                            idle <- snapshot.state = SessionRunState.Idle
                                                        | Some(Ok(ServerFrame.Problem problem)) ->
                                                            failtestf "%O" problem
                                                        | Some(Ok _) -> ()
                                                        | Some(Error detail) -> failtest detail.text
                                                        | None ->
                                                            failtest
                                                                "Host disconnected before admitted work completed."

                                                    return ()
                                                })
                                            (fun () -> task { return! observer.Close() }))

                                    hostStop.Cancel()
                                    let! awaited13 = host
                                    Expect.equal awaited13 (Ok()) "explicit shutdown"

                                    use store = Galatea.Agent.Store.Open(Path.Combine(directory, "agent"))

                                    Expect.isFalse
                                        (Fixtures.hasSharedHost path)
                                        "stopped host removed discovery before releasing the supervisor lock"

                                    let saved = store.Sessions() |> List.exactlyOne
                                    let (Galatea.Agent.SessionId savedId) = saved.id
                                    Expect.equal savedId admittedSession "admitted Session survives client exit"

                                    use _claim =
                                        BackendDiscovery.claimSupervisor directory |> Result.defaultWith failtest

                                    File.Delete(Path.Combine(root, "attachment.txt"))

                                    Expect.isTrue
                                        (Directory.EnumerateFiles(
                                            store.SessionDirectory saved.id,
                                            "*",
                                            SearchOption.AllDirectories
                                         )
                                         |> Seq.exists (fun file -> File.ReadAllText file = "original attachment"))
                                        "host captures bytes before acknowledging"

                                    Expect.isTrue
                                        (store.Path saved.id
                                         |> List.exists (fun message ->
                                             match message.body with
                                             | Galatea.Agent.MessageBody.Assistant _ -> true
                                             | _ -> false))
                                        "the admitted message was answered"
                                finally
                                    Directory.Delete(root, true)
                        }
                    testCaseTask "shared HTTP clients refuse oversized input and remain usable"
                    <| fun () ->
                        task {
                            let root = TestPaths.temporaryPath "galatea-client-"

                            let directory = Path.Combine(root, "data")
                            Directory.CreateDirectory root |> ignore
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                            use hostStop = new CancellationTokenSource()

                            let host =
                                AgentBackend.start Fixtures.services directory None ignore ignore hostStop.Token

                            let timer = Stopwatch.StartNew()

                            while not (Fixtures.hasSharedHost directory)
                                  && timer.Elapsed < TimeSpan.FromSeconds 5. do
                                do! System.Threading.Tasks.Task.Delay(10)

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! client =
                                                SocketClientConnection.AttachRunning(directory, timeout.Token)

                                            let client = client |> Result.defaultWith failtest

                                            return!
                                                (Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            let request =
                                                                Request.Message
                                                                    {
                                                                        id = "oversized"
                                                                        target =
                                                                            MessageTarget.Selector(
                                                                                "main",
                                                                                { SessionSetup.empty with
                                                                                    workdir =
                                                                                        Some(AbsolutePath.create root)
                                                                                }
                                                                            )
                                                                        text = String('中', 180000)
                                                                        attachments = []
                                                                        admission = MessageAdmission.Default
                                                                        non_interactive = false
                                                                        context_only = false
                                                                        json_schema = None
                                                                        command = None
                                                                    }

                                                            let! awaited15 = client.Send(request, timeout.Token)

                                                            match awaited15 with
                                                            | Error problem ->
                                                                Expect.equal
                                                                    problem.id
                                                                    (Some "oversized")
                                                                    "local refusal preserves request identity"
                                                            | Ok() -> failtest "oversized request reached the backend"

                                                            let! awaited16 =
                                                                exchange
                                                                    client
                                                                    1024
                                                                    (ClientProtocol.encode (
                                                                        Request.Sessions("mine", SessionsQuery.empty)
                                                                    ))
                                                                    timeout.Token

                                                            let response = awaited16 |> ok

                                                            match ClientProtocol.readFrame 1048576 response |> ok with
                                                            | ServerFrame.Reply("mine", HostReply.Sessions(_)) ->
                                                                return ()
                                                            | value ->
                                                                return
                                                                    failtestf
                                                                        "Expected a correlated sessions response, got %O"
                                                                        value
                                                        })
                                                    (fun () -> task { return! client.Close() }))
                                        })
                                    (fun () ->
                                        task {
                                            hostStop.Cancel()
                                            let! awaited18 = host
                                            awaited18 |> ignore
                                            return Directory.Delete(root, true)
                                        }))
                        }
                ]
        ]
