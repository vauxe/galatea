module Galatea.App.ClientTransitionTests

open System
open System.Text.Json
open Expecto
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private apply action state =
    (ClientTransition.update 0L) (ClientEvent.Act action) state

let private withEditor key editor state =
    { state with
        interaction =
            { state.interaction with
                editors = state.interaction.editors.Add(key, editor)
            }
    }

let private message effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(Request.Message value) -> Some value
        | _ -> None)

let private session =
    {
        group_id = None
        session = "s"
        selector = "main"
        title = None
        preview = ""
        parent = None
        state = SessionRunState.Idle
        stepping = false
        binding =
            {
                provider = None
                model = "echo"
                reasoning_effort = None
                tools = []
                permission_mode = SessionPermissionMode.Ask
            }
        todos = None
        question = None
        root = "s"
        profile = None
        workspace = WorkspaceSnapshot.Dir((absolutePath "/project"), SnapshotAccess.ReadWrite)
        head = None
        budget_limit = None
        revision = 0L
        instance = "fixture"
        tokens_charged = 0L
        context =
            {
                estimated_tokens = None
                window_tokens = 1000L
            }
    }

let private historyRequest effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(Request.ReadHistory(id,
                                                {
                                                    view = HistoryReadView.Conversation query
                                                })) -> Some(id, query)
        | _ -> None)

let private historyItem position =
    (TestJson.objectValue
        [
            "id", box ("input:" + string position)
            "record", box (string position)
            "sequence", box (position)
            "kind", box ("user")
            "label", box ("Message")
            "text", box ("message " + string position)
            "source", box ("user")
        ])

let private historyPage id boundary cursor positions state =
    let data =
        TestJson.element (
            TestJson.objectValue
                [
                    "snapshot", box (boundary)
                    "entries", box (positions |> List.map historyItem)
                    "cursor", box (cursor)
                ]
        )

    (ClientTransition.update 0L) (ClientEvent.Received(HistoryResponseFixtures.notification "s" (id, data))) state

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "Settings and Setup opened from a Group return to the Session composer"
                <| fun () ->
                    for openAction, closeAction in
                        [
                            ClientAction.OpenPanel PanelKind.Settings, ClientAction.ClosePanel
                            ClientAction.OpenSetup, ClientAction.Escape
                        ] do
                        let initial = ClientState.create (absolutePath "/project") "main"

                        let group =
                            { initial with
                                active = ActiveSurface.Group "group"
                                interaction =
                                    { initial.interaction with
                                        terminal =
                                            { initial.interaction.terminal with
                                                FocusedKey = "channel:group:message"
                                                FocusedRegion = FocusRegion.Composer.key
                                            }
                                    }
                            }

                        let opened, _ = apply openAction group

                        Expect.equal
                            opened.active
                            (ActiveSurface.Session initial.lastSession)
                            "settings switches to the private Session"

                        let closed, _ = apply closeAction opened

                        Expect.equal
                            closed.interaction.terminal.FocusedRegion
                            FocusRegion.Composer.key
                            "closing settings returns to the Session composer region"

                        Expect.equal
                            closed.interaction.terminal.FocusedKey
                            ""
                            "the Group composer key does not leak into the Session"

                testCase "clock advancement leaves pending metadata and presentation alone"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let initial =
                        { initial with
                            connection = ConnectionState.Connected
                            metadataRefresh = [ "main" ]
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ((initial.conversations["main"]) |> ConversationState.bind ("session"))
                                )
                        }

                    let next, effects = ClientTransition.update 1234L ClientEvent.Tick initial

                    Expect.equal next.nowMs 1234L "the clock advances"
                    Expect.isEmpty effects "a tick admits no requests"
                    Expect.equal next.metadataRefresh initial.metadataRefresh "metadata remains queued"
                    Expect.isTrue (obj.ReferenceEquals(next.interaction, initial.interaction)) "presentation is reused"

                    let earlier, _ = ClientTransition.update 500L ClientEvent.Tick next
                    Expect.equal earlier.nowMs next.nowMs "the clock is monotonic"

                testCase "composer Tab completes a slash command and a second Tab accepts it"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let draft = withEditor (EditorKey.Message "main") (TextEditor("/he")) initial
                    let completed, effects = apply ClientAction.ComposerTab draft

                    Expect.equal (ClientState.composerEditor completed).Text "/help" "first Tab completes the name"
                    Expect.isNone completed.panel "completion leaves the panel closed"
                    Expect.isEmpty effects "completion starts no operation"

                    let accepted, effects = apply ClientAction.ComposerTab completed
                    Expect.isTrue accepted.interaction.shortcutsOpen "second Tab opens Shortcuts"
                    Expect.isNone accepted.panel "Shortcuts leaves the stack empty"
                    Expect.equal (ClientState.composerEditor accepted).Text "" "acceptance clears the slash draft"
                    Expect.isEmpty effects "Help sends no request"

                    let _, effects = apply ClientAction.ComposerTab initial
                    Expect.equal effects [ ClientEffect.FocusNext ] "plain Tab traverses terminal controls"

                testCase "slash pointer acceptance resolves the displayed action instead of the highlighted row"
                <| fun () ->
                    let draft =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") (TextEditor "/")

                    let accepted, effects =
                        apply (ClientAction.AcceptSlash(ClientAction.OpenPanel PanelKind.Status)) draft

                    Expect.equal
                        (accepted.panel |> Option.map _.name)
                        (Some PanelKind.Status)
                        "the clicked row opens Status"

                    Expect.equal accepted.selected draft.selected "the highlighted New session command did not run"
                    Expect.equal (ClientState.composerEditor accepted).Text "" "acceptance clears the slash"

                    match effects with
                    | [ ClientEffect.Send(Request.HostStatus(id, None, None)) ] ->
                        Expect.equal
                            (accepted.panel |> Option.bind (PanelRouter.activeRequest accepted))
                            (Some id)
                            "Status owns its host query"
                    | other -> failtestf "Expected a host status query, got %O" other

                testCase "composer Enter accepts a slash command using a repeatable conversation identity"
                <| fun () ->
                    let draft =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") (TextEditor("/new session"))

                    let first, effects = apply ClientAction.ComposerEnter draft
                    let replayed, replayEffects = apply ClientAction.ComposerEnter draft

                    Expect.notEqual first.selected draft.selected "New session selects a fresh conversation"
                    Expect.equal replayed.selected first.selected "the same snapshot allocates the same identity"
                    Expect.equal replayEffects effects "the same input describes the same effects"

                    Expect.equal
                        (first.interaction.editor (EditorKey.Message "main")).Text
                        ""
                        "acceptance clears the slash"

                    Expect.equal
                        (ClientState.composerEditor draft).Text
                        "/new session"
                        "the input snapshot retains its draft"

                testCase "pasting a multiline slash argument keeps intent and validates before clearing the draft"
                <| fun () ->
                    let attached =
                        ClientState.create (absolutePath "/project") "main"
                        |> ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                        |> fst

                    let applyTo state action = apply action state |> fst
                    let typed = applyTo attached (ClientAction.TypeComposerText "/btw ")
                    let pasted = applyTo typed (ClientAction.PasteComposerText " first\r\nsecond ")
                    let _, effects = apply ClientAction.ComposerEnter pasted

                    Expect.exists
                        effects
                        (function
                        | ClientEffect.Send(Request.Btw(_, "s", "first\nsecond")) -> true
                        | _ -> false)
                        "the pasted argument is sent as a side question"

                    let literal = applyTo pasted ClientAction.ComposerDismiss
                    let _, effects = apply ClientAction.ComposerEnter literal
                    Expect.equal (message effects).text "/btw  first\nsecond " "Escape sends the literal draft"

                    let whole = applyTo attached (ClientAction.PasteComposerText "/btw whole paste")
                    let _, effects = apply ClientAction.ComposerEnter whole
                    Expect.equal (message effects).text "/btw whole paste" "whole-command paste stays literal"

                    let oversized =
                        applyTo
                            typed
                            (ClientAction.PasteComposerText(String('é', ClientLimits.maxQuestionUtf8Bytes / 2 + 1)))

                    let kept, effects = apply ClientAction.ComposerEnter oversized
                    Expect.isEmpty effects "oversized argument is refused locally"

                    Expect.equal
                        (ClientState.composerEditor kept).Text
                        (ClientState.composerEditor oversized).Text
                        "draft stays intact"

                testCase "side answers, disconnects and late refusals stay with the requesting panel"
                <| fun () ->
                    let receive value =
                        ClientTransition.update 0L (ClientEvent.Received value)

                    let attached =
                        ClientState.create (absolutePath "/project") "main"
                        |> receive (ServerFrame.Event(HostEvent.Session session))
                        |> fst

                    let opened, effects = apply (ClientAction.AskSideQuestion "private words") attached

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Btw(id, "s", "private words")) -> Some id
                            | _ -> None)

                    let other, _ =
                        receive (ServerFrame.Reply(id, HostReply.Btw("elsewhere", "wrong"))) opened

                    Expect.equal
                        other.panel.Value.notice
                        (Some(PanelNotice.Attention Response.mismatch))
                        "same ID on another Session reports a protocol error"

                    Expect.isNone (PanelRouter.activeRequest other other.panel.Value) "panel wait completed"

                    let problem =
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = ProblemCode.Refused
                                text = "private refusal"
                            }

                    let failed, _ = receive problem opened

                    Expect.equal
                        failed.panel.Value.notice
                        (Some(PanelNotice.Attention "private refusal"))
                        "error is in the panel"

                    let closed, effects = apply ClientAction.Escape opened
                    Expect.isEmpty effects "Esc sends no cancel"
                    let late, _ = receive problem closed
                    Expect.isNone late.panel "dismissed panel stays closed"
                    Expect.equal late.records attached.records "no transcript entry"

                    Expect.isFalse
                        (late.feedback.conditions
                         |> Map.exists (fun _ condition -> condition.text = "private refusal"))
                        "late error does not become shared feedback"

                    let disconnected, _ =
                        ClientTransition.update 0L (ClientEvent.Disconnected "lost") opened

                    Expect.isSome disconnected.panel.Value.notice "pending side request reports disconnect"
                    let _, effects = ClientTransition.update 0L ClientEvent.Reconnected disconnected

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Btw _) -> true
                             | _ -> false))
                        "no retry"

                testCase "omni acceptance checks current availability and preserves a non-slash draft"
                <| fun () ->
                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") (TextEditor("unsent"))

                    let query text state =
                        let opened, _ = apply ClientAction.OpenOmniPalette state
                        apply (ClientAction.SetOmniEditor(TextEditor text)) opened |> fst

                    let unavailable, effects =
                        query "Stop" initial
                        |> apply (ClientAction.AcceptOmni(Some ClientAction.StopAgent))

                    Expect.isEmpty effects "a disabled choice emits no control"
                    Expect.isNone unavailable.interaction.omniPalette "acceptance closes the palette"

                    Expect.equal unavailable.notice (Some "Send a message to start this chat.") "show the reason"

                    Expect.equal (ClientState.composerEditor unavailable).Text "unsent" "keep the original draft"

                    let offline =
                        query
                            "Reconnect"
                            { initial with
                                connection = ConnectionState.Disconnected
                            }

                    let reconnected, effects = apply (ClientAction.AcceptOmni None) offline

                    Expect.equal effects [ ClientEffect.Reconnect ] "reconnect is an effect"
                    Expect.isNone reconnected.interaction.omniPalette "accepting reconnect closes the palette"

                    Expect.equal
                        (ClientState.composerEditor reconnected).Text
                        "unsent"
                        "keep the draft through reconnect"

                    let online =
                        { offline with
                            connection = ConnectionState.Connected
                        }

                    let ignored, effects =
                        apply (ClientAction.AcceptOmni(Some ClientAction.Reconnect)) online

                    Expect.isEmpty effects "a stale pointer choice cannot reconnect"

                    Expect.isSome
                        ignored.interaction.omniPalette
                        "an unavailable pointer target leaves the palette open"

                testCase "a head that moves back reloads history, ignores an older in-flight page, and keeps the draft"
                <| fun () ->
                    let step event state = ClientTransition.update 0L event state

                    let at head =
                        ClientEvent.Received(ServerFrame.Event(HostEvent.Session { session with head = Some head }))

                    // Inputs on one path: each follows the one before it.
                    let historyPage id (_: int64) (_: string option) (positions: int64 list) state =
                        let messages =
                            positions
                            |> List.mapi (fun index position ->
                                HistoryResponseFixtures.user
                                    "s"
                                    (string position)
                                    (if index = 0 then
                                         None
                                     else
                                         Some(string positions[index - 1]))
                                    position
                                    ("message " + string position))

                        step
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.History("s", HistoryResponseFixtures.page messages [] None)
                                )
                            ))
                            state

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") (TextEditor("unsent draft"))

                    let loading, effects = step (at "10") initial
                    let first, _ = historyRequest effects
                    let loaded, _ = historyPage first 10L None [ 5L; 10L ] loading

                    // A head the client has not read starts a read after the newest record it holds.
                    let pending, effects = step (at "15") loaded
                    let stale, query = historyRequest effects
                    Expect.equal query.after (Some 10L) "an unread head reads after the newest record"

                    // The head moving back to a record the client holds is a rewind.
                    let rewound, effects = step (at "5") pending
                    let fresh, query = historyRequest effects
                    Expect.isNone query.after "a rewind reloads the conversation from its head"
                    Expect.isEmpty (ClientState.conversation rewound).items "old records disappear"

                    Expect.equal
                        rewound.interaction.editors[EditorKey.Message "main"].Text
                        "unsent draft"
                        "local editor survives"

                    let ignored, effects = historyPage stale 15L None [ 15L ] rewound

                    Expect.isEmpty effects "the stale page leaves the valid reload in flight"
                    Expect.equal ignored.records rewound.records "the stale page cannot enter the Session record cache"

                    Expect.isFalse
                        ((ClientState.conversation ignored).items.ContainsKey "input:15")
                        "stale page cannot restore the suffix"

                    let restored, _ = historyPage fresh 20L None [ 5L ] ignored

                    Expect.isTrue
                        ((ClientState.conversation restored).items.ContainsKey "input:5")
                        "the kept prefix is loaded"

                    Expect.isFalse
                        ((ClientState.conversation restored).items.ContainsKey "input:10")
                        "the removed suffix stays absent"

                    Expect.isFalse
                        ((ClientState.conversation restored).items.ContainsKey "input:15")
                        "loading the kept prefix cannot bring back the stale page"
                testCase "a new question keeps the conversation reader and its selection in place"
                <| fun () ->
                    let emit snapshot =
                        ClientTransition.update 0L (ClientEvent.Received(ServerFrame.Event(HostEvent.Session snapshot)))
                        >> fst

                    let state = ClientState.create (absolutePath "/project") "main" |> emit session

                    let snapshot =
                        { session with
                            question =
                                Some
                                    {
                                        id = "question"
                                        kind = QuestionKind.Prompt
                                        text = "Continue?"
                                        options = [ "Yes"; "No" ]
                                    }
                        }

                    let entry =
                        {
                            id = "entry"
                            kind = TranscriptKind.UserMessage
                            summary = TranscriptSummary.plain ""
                            text = String.replicate 10 "Read this line.\n"
                            readFailed = false
                            state = ItemState.Complete
                            complete = true
                            expanded = false
                        }

                    let reader = TranscriptState().SetEntries([ entry ]).Layout(80, 4)

                    let selected =
                        reader.MoveToStart().ToggleKeyboardSelection().MoveCursor(1, true).JumpToLatest()

                    Expect.isSome selected.Selection "the following reader has a selection"
                    Expect.isTrue selected.Follow "selection protection is independent of the scroll lock"

                    for region, reader in
                        [
                            FocusRegion.Conversation, reader
                            FocusRegion.Composer, reader.Scroll(-1)
                            FocusRegion.Composer, selected
                        ] do
                        let viewing =
                            { state with
                                interaction =
                                    { state.interaction with
                                        terminal =
                                            { state.interaction.terminal with
                                                FocusedRegion = region.key
                                            }
                                        readers = Map.ofList [ state.readerKey, reader ]
                                    }
                            }

                        let updated = emit snapshot viewing
                        Expect.isNone updated.panel "no question dock interrupts reading"
                        Expect.equal updated.focusOrigin viewing.focusOrigin "focus stays where the user left it"
                        Expect.isTrue (ClientState.hasQuestions updated) "the footer can still open the question"

                        Expect.equal
                            (updated.interaction.reader updated.readerKey).Selection
                            reader.Selection
                            "selection survives"

                    Expect.equal
                        ((emit snapshot state).panel |> Option.map _.name)
                        (Some PanelKind.Question)
                        "idle composer still opens the question"

                testCase "double Escape previews history and editing cancels the prime"
                <| fun () ->
                    let initial, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                            (ClientState.create (absolutePath "/project") "main")

                    let initial =
                        { initial with
                            connection = ConnectionState.Connected
                        }

                    let primed, effects = apply ClientAction.Escape initial
                    Expect.isTrue primed.interaction.backtrackPrimed "first press primes"
                    Expect.isNone primed.panel "first press does not open a view"
                    Expect.isEmpty effects "preview has no destructive effect"
                    let browsing, effects = apply ClientAction.Escape primed

                    Expect.equal
                        (browsing.panel |> Option.map _.name)
                        (Some PanelKind.Rewind)
                        "second press opens picker"

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Control _) -> true
                             | _ -> false))
                        "browsing never rewinds"

                    let cancelled, _ = apply ClientAction.ClosePanel browsing
                    Expect.isNone cancelled.panel "Escape can leave without changing history"

                    let typed, _ =
                        apply (ClientAction.SetEditor(EditorKey.Message "main", TextEditor("draft"))) primed

                    let empty, _ =
                        apply (ClientAction.SetEditor(EditorKey.Message "main", TextEditor())) typed

                    let fresh, _ = apply ClientAction.Escape empty
                    Expect.isNone fresh.panel "typing resets the pair"

                    let busy =
                        { initial with
                            sessions =
                                initial.sessions.observe
                                    DetailSource.Read
                                    ({ session with
                                        state = SessionRunState.Running
                                        stepping = true
                                    })
                        }

                    Expect.isFalse (ClientState.canBacktrack busy) "execution owns cancellation"
                    Expect.isFalse (ClientState.canBacktrack typed) "draft is not overwritten"
                testCase "Escape distinguishes a model step from background task execution"
                <| fun () ->
                    let select snapshot =
                        ClientState.create (absolutePath "/project") "main"
                        |> ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session snapshot)))
                        |> fst

                    let background =
                        select
                            { session with
                                state = SessionRunState.Running
                                stepping = false
                            }

                    Expect.isFalse (ClientState.executionActive background) "background tasks do not consume Esc"
                    Expect.isTrue (ClientState.canBacktrack background) "rewind is available between model steps"
                    let primed, effects = apply ClientAction.Escape background
                    Expect.isEmpty effects "the first Esc does not stop background tasks"
                    Expect.isTrue primed.interaction.backtrackPrimed "the first Esc primes rewind"

                    let stepping =
                        select
                            { session with
                                state = SessionRunState.Waiting
                                stepping = true
                            }

                    Expect.isTrue
                        (ClientState.executionActive stepping)
                        "the step is active while the Session has a question"

                    Expect.isFalse (ClientState.canBacktrack stepping) "rewind cannot run during a step"
                    let _, effects = apply ClientAction.Escape stepping

                    Expect.exists
                        effects
                        (function
                        | ClientEffect.Send(Request.Control(_, ControlRequest.Cancel("s", None))) -> true
                        | _ -> false)
                        "Esc cancels the model step"

                testCase "metadata from an old host instance triggers a fresh selected Session read"
                <| fun () ->
                    let old =
                        ClientState.create (absolutePath "/project") "main"
                        |> ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                        |> fst

                    let cached, noRead = apply ClientAction.RefreshSelectedSessionMetadata old
                    Expect.isEmpty noRead "known metadata from the current instance is sufficient"

                    let restarted =
                        { cached with
                            host = Some { instance = "restarted-host" }
                        }

                    let _, effects = apply ClientAction.RefreshSelectedSessionMetadata restarted

                    Expect.exists
                        effects
                        (function
                        | ClientEffect.Send(Request.GetSession(_, target)) -> target = session.session
                        | _ -> false)
                        "the old snapshot cannot satisfy the new host read"

                testCase "reference search returns no candidates for invalid working directories"
                <| fun () ->
                    let missing =
                        System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"))

                    for path in [ ""; " "; "relative/workdir"; missing; missing + "\u0000" ] do
                        Expect.isEmpty
                            (LocalPaths.find path "" System.Threading.CancellationToken.None)
                            "path lookup does not enumerate an invalid directory"

                testCase "external editor completion preserves a newer revision"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let key = EditorKey.Message "main"
                    let original = TextEditor "original"
                    let initial = withEditor key original initial
                    let editing, effects = apply ClientAction.OpenExternalEditor initial

                    Expect.contains
                        effects
                        (ClientEffect.OpenExternalEditor(
                            ExternalEditTarget.Composer key,
                            original.Version,
                            "original",
                            ".md"
                        ))
                        "the editor captures a draft revision"

                    let newer = original.Replace "newer"
                    let editing, _ = apply (ClientAction.SetEditor(key, newer)) editing

                    let updated, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.ExternalEditFinished(
                                ExternalEditTarget.Composer key,
                                original.Version,
                                Ok "edited"
                            ))
                            editing

                    Expect.equal (ClientState.composerEditor updated).Text "newer" "a late edit keeps newer typing"

                    Expect.stringContains
                        (defaultArg updated.notice "")
                        "Kept the current draft"
                        "a stale edit has feedback"

                testCase "external editor is disabled by a panel or exit drain"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let covered, _ = apply (ClientAction.OpenPanel PanelKind.Close) initial
                    let exiting, _ = apply (ClientAction.SetExiting true) initial

                    for state, reason in
                        [
                            covered, "Close the current panel first."
                            exiting, "Exiting; cannot open external editor."
                        ] do
                        Expect.equal
                            (CommandRegistry.reason state ClientAction.OpenExternalEditor)
                            (Some reason)
                            "command palette reports the restriction"

                        let refused, effects = apply ClientAction.OpenExternalEditor state
                        Expect.isEmpty effects "direct dispatch launches no editor"
                        Expect.equal refused.notice (Some reason) "keyboard action reports the same reason"

                testCase "external editor applies CRLF and CR as one LF edit"
                <| fun () ->
                    let key = EditorKey.Message "main"
                    let original = TextEditor "original"

                    let editing, _ =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor key original
                        |> apply ClientAction.OpenExternalEditor

                    let updated, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.ExternalEditFinished(
                                ExternalEditTarget.Composer key,
                                original.Version,
                                Ok "first\r\nsecond\rthird\n"
                            ))
                            editing

                    let editor = ClientState.composerEditor updated
                    Expect.equal editor.Text "first\nsecond\nthird\n" "the composer receives LF"
                    Expect.equal (editor.Undo()).Text original.Text "one undo restores the previous draft"

                testCase "Context refreshes after Manage tools and keeps its latest read through compaction"
                <| fun () ->
                    let receive notification state =
                        ClientTransition.update 0L (ClientEvent.Received notification) state

                    let readId effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.ReadHistory(id, { view = HistoryReadView.Context })) -> Some id
                            | _ -> None)

                    let attached =
                        ClientState.create (absolutePath "/project") "main"
                        |> receive (ServerFrame.Event(HostEvent.Session session))
                        |> fst

                    let opened, effects = apply (ClientAction.OpenPanel PanelKind.Context) attached
                    let initial = readId effects
                    let tools, _ = apply ClientAction.BrowseTools opened

                    Expect.equal
                        (tools.panel |> Option.map _.name)
                        (Some PanelKind.Tools)
                        "the Tools panel covers Context"

                    let returned, effects = apply ClientAction.ClosePanel tools
                    let refreshed = readId effects
                    Expect.notEqual refreshed initial "returning from Tools requests a fresh breakdown"

                    let prior, latest, id =
                        ([
                            { session with head = Some "new-head" }
                            { session with
                                head = Some "new-head"
                                binding =
                                    { session.binding with
                                        tools = [ "read" ]
                                    }
                            }
                            { session with
                                head = Some "new-head"
                                binding =
                                    { session.binding with
                                        tools = [ "read" ]
                                    }
                                tokens_charged = 10L
                            }
                         ]
                         |> List.fold
                             (fun (previous, state, id) snapshot ->
                                 let next, effects = receive (ServerFrame.Event(HostEvent.Session snapshot)) state
                                 let newer = readId effects
                                 Expect.notEqual newer id "Session changes supersede the outstanding read"
                                 id :: previous, next, newer)
                             ([ initial ], returned, refreshed))

                    let compacting, effects = apply (ClientAction.CompactContext None) latest

                    let compact =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Control(id, ControlRequest.Compact("s", None))) -> Some id
                            | _ -> None)

                    Expect.equal
                        (compacting.panel |> Option.bind (PanelRouter.activeRequest compacting))
                        (Some id)
                        "Compact preserves the active read"

                    let context read value =
                        receive (ServerFrame.Reply(read, HostReply.History("s", HistoryReply.Context value)))
                        >> fst

                    let newest =
                        { QueryResponseFixtures.context with
                            mcp_tools_tokens = 0L
                        }

                    let resolved = context id newest compacting

                    let resolved, _ =
                        receive
                            (ServerFrame.Reply(compact, HostReply.Accepted(AdmissionKind.Control, "s", "compact", 0L)))
                            resolved

                    let final =
                        (resolved, prior)
                        ||> List.fold (fun state old -> context old QueryResponseFixtures.context state)

                    match final.panel with
                    | Some({ state = PanelPage.Context actual } as panel) ->
                        Expect.isNone (PanelRouter.activeRequest final panel) "the Context read is settled"
                        Expect.equal actual (Some newest) "stale reads cannot replace the breakdown"
                    | other -> failtestf "Expected the Context panel, got %O" other

                testCase "reload dispatches a settings request and displays the result"
                <| fun () ->
                    let initial =
                        { ClientState.create (absolutePath "/project") "main" with
                            connection = ConnectionState.Connected
                        }

                    let reload =
                        CommandRegistry.root |> List.find (fun command -> command.name = "reload")

                    let pending, effects = apply reload.action initial

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Settings(id, SettingsRequest.Reload)) -> Some id
                            | _ -> None)

                    let next, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.defaults))))
                            pending

                    Expect.equal
                        next.feedback.transient
                        (Some "Reloaded MCP servers and Skills.")
                        "reload confirms success"

                testCase "draft Plan survives message acceptance until the Session binding arrives"
                <| fun () ->
                    let editor = TextEditor("draft kept while changing mode")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let draft, _ = apply ClientAction.TogglePlanMode initial

                    Expect.equal
                        draft.feedback.transient
                        (Some "Permission mode: plan.")
                        "draft mode change has feedback"

                    Expect.equal
                        (ClientState.composerEditor draft).Text
                        editor.Text
                        "switching mode preserves typed text"

                    let pending, effects =
                        ClientDrafts.submitDraft
                            "send"
                            "main"
                            (EditorKey.Message "main")
                            editor.Text
                            editor.Version
                            draft

                    match (message effects).target with
                    | MessageTarget.Selector(_, setup) ->
                        Expect.equal
                            setup.permission_mode
                            (Some SessionPermissionMode.Plan)
                            "Plan goes with the first message"
                    | _ -> failtest "expected the draft target"

                    let accepted, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    "send",
                                    HostReply.Accepted(AdmissionKind.Message, session.session, "input", 1L)
                                )
                            ))
                            pending

                    Expect.equal
                        (ClientState.permissionMode None accepted)
                        SessionPermissionMode.Plan
                        "accepted draft still displays Plan"

                    let observed, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                            accepted

                    Expect.equal
                        (ClientState.permissionMode None observed)
                        session.binding.permission_mode
                        "the actual binding takes over"

                    Expect.isNone
                        (ClientState.conversation observed).setup.permissionMode
                        "the draft binding is retired"

                testCase "rewind preparation restores complete input only after acceptance and keeps newer drafts"
                <| fun () ->
                    let step event state = ClientTransition.update 0L event state

                    let initial, _ =
                        step
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                            (ClientState.create (absolutePath "/project") "main")

                    let initial =
                        { initial with
                            connection = ConnectionState.Connected
                            interaction =
                                { initial.interaction with
                                    terminal =
                                        { initial.interaction.terminal with
                                            FocusedKey = "conversation-item"
                                            FocusedRegion = "conversation"
                                        }
                                }
                        }

                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Rewind) initial
                    let preparing, effects = apply (ClientAction.RewindPrompt "turn-input") opened

                    let read =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.ReadHistory(id, { view = HistoryReadView.InputDraft _ })) ->
                                Some id
                            | _ -> None)

                    let draft =
                        {
                            input = "turn-input"
                            text = String.replicate 8000 "原文"
                        }

                    let rewinding, effects =
                        step
                            (ClientEvent.Received(
                                ServerFrame.Reply(read, HostReply.History("s", HistoryReply.InputDraft draft))
                            ))
                            preparing

                    let control =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Control(id, ControlRequest.Rewind(_, "turn-input"))) -> Some id
                            | _ -> None)

                    Expect.equal
                        (ClientState.composerEditor rewinding).Text
                        ""
                        "loading and submitting do not overwrite input"

                    let typed, _ =
                        apply (ClientAction.SetEditor(EditorKey.Message "main", TextEditor("new draft"))) rewinding

                    let accepted, _ =
                        step
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    control,
                                    HostReply.Accepted(AdmissionKind.Control, "s", "control-record", 20L)
                                )
                            ))
                            typed

                    Expect.equal
                        (ClientState.composerEditor accepted).Text
                        (draft.text + "\n\nnew draft")
                        "exact original and newer draft survive"

                    Expect.isNone accepted.panel "successful edit returns to composer"

                    Expect.equal accepted.focusOrigin.region FocusRegion.Composer "composer receives focus"

                    Expect.isNone
                        (FocusReturns.surface accepted.interaction.focusReturns)
                        "rewind consumes the transcript return"

                    let reopenedPanel, _ = apply (ClientAction.OpenPanel PanelKind.Settings) accepted
                    let returned, _ = apply ClientAction.ClosePanel reopenedPanel
                    Expect.isTrue (ClientState.composerFocused returned) "later panels also return to composer"

                    let closed, _ = apply ClientAction.ClosePanel preparing
                    let reopened, _ = apply (ClientAction.OpenPanel PanelKind.Rewind) closed

                    let ignored, effects =
                        step
                            (ClientEvent.Received(
                                ServerFrame.Reply(read, HostReply.History("s", HistoryReply.InputDraft draft))
                            ))
                            reopened

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Control _) -> true
                             | _ -> false))
                        "cancelled preparation cannot rewind after reopening"

                    Expect.equal (ClientState.composerEditor ignored).Text "" "cancelled input is not restored"

                    for navigation in
                        [
                            ClientAction.OpenPanel PanelKind.Settings
                            ClientAction.JumpToLatest
                            ClientAction.NewSession "other"
                        ] do
                        let left, _ = apply navigation preparing
                        let returned, _ = apply ClientAction.ClosePanel left

                        let _, effects =
                            step
                                (ClientEvent.Received(
                                    ServerFrame.Reply(read, HostReply.History("s", HistoryReply.InputDraft draft))
                                ))
                                returned

                        Expect.isFalse
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Control _) -> true
                                 | _ -> false))
                            "leaving preparation permanently invalidates the read"

                    let changed, _ =
                        apply (ClientAction.SetEditor(EditorKey.Message "main", TextEditor("keep"))) preparing

                    let unchanged, effects =
                        step
                            (ClientEvent.Received(
                                ServerFrame.Reply(read, HostReply.History("s", HistoryReply.InputDraft draft))
                            ))
                            changed

                    Expect.isEmpty effects "editing during preparation cancels mutation"
                    Expect.equal (ClientState.composerEditor unchanged).Text "keep" "newer draft stays exact"
                testCase "reference entry and dismissal are complete client transitions"
                <| fun () ->
                    let step action state =
                        ClientTransition.update 0L (ClientEvent.Act action) state |> fst

                    let initial = ClientState.create (absolutePath "/project") "main"
                    let opened = initial |> step (ClientAction.InsertComposerText "@")

                    Expect.isSome opened.interaction.reference "typing a marker opens the picker"
                    Expect.isNone opened.panel "the picker leaves the stack empty"

                    Expect.equal
                        (opened.interaction.reference
                         |> Option.map (fun reference -> reference.target, reference.start))
                        (Some("main", 0))
                        "the transition owns the insertion origin"

                    Expect.equal
                        opened.interaction.editors[(EditorKey.Message "main")].Text
                        "@"
                        "the marker is inserted once"

                    let closed = opened |> step ClientAction.ClosePanel
                    Expect.isNone closed.interaction.reference "every close path clears the origin"

                    Expect.equal
                        closed.interaction.editors[(EditorKey.Message "main")].Text
                        "@"
                        "closing preserves the draft"

                    let quoted =
                        initial
                        |> step (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("`")))
                        |> step (ClientAction.InsertComposerText "@")

                    Expect.isNone quoted.panel "a marker inside code is ordinary text"
                    let shell = initial |> step (ClientAction.InsertComposerText "!")
                    Expect.isTrue (ClientState.conversation shell).shellMode "shell prefix changes the input mode"

                testCase "queued input joins the path after the turn it followed and is not a rewind"
                <| fun () ->
                    let receive notification state =
                        ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

                    let message record state =
                        receive (ServerFrame.Event(HostEvent.Message record)) state

                    let at head state =
                        receive (ServerFrame.Event(HostEvent.Session { session with head = Some head })) state

                    // M arrives while the step runs (sequence 2), then joins the path after the result (sequence 4).
                    let queued = HistoryResponseFixtures.queuedUser "s" "m" 2L "while working"

                    let state =
                        ClientState.create (absolutePath "/project") "main"
                        |> at "u"
                        |> message (HistoryResponseFixtures.user "s" "u" None 1L "start")
                        |> message queued
                        |> message (
                            HistoryResponseFixtures.assistant
                                "s"
                                "a"
                                (Some "u")
                                3L
                                ""
                                [ HistoryResponseFixtures.call "c" "run" "{}" ]
                        )
                        |> message (
                            HistoryResponseFixtures.finished
                                "s"
                                "r"
                                (Some "a")
                                4L
                                "c"
                                (HistoryResponseFixtures.outcome OutcomeKind.Returned "ok")
                        )
                        |> at "r"
                        |> message (HistoryResponseFixtures.user "s" "m" (Some "r") 2L "while working")
                        |> at "m"

                    Expect.equal
                        (state.records["s"] |> SessionRecords.chain |> List.map _.id)
                        [ "u"; "a"; "r"; "m" ]
                        "the path follows parents, not arrival sequences"

                    Expect.isFalse
                        (ClientState.headRewound { session with head = Some "m" } state)
                        "attaching queued input is not a rewind"

                    Expect.isTrue
                        (state.conversations["main"].items.ContainsKey "input:m")
                        "the conversation keeps its rows"

                    Expect.isTrue
                        (ClientState.headRewound { session with head = Some "u" } state)
                        "a head that a held message follows is a rewind"

                testCase "a live branch change drops the abandoned records and rows"
                <| fun () ->
                    let receive notification state =
                        ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

                    let message record state =
                        receive (ServerFrame.Event(HostEvent.Message record)) state

                    let state =
                        ClientState.create (absolutePath "/project") "main"
                        |> receive (ServerFrame.Event(HostEvent.Session { session with head = Some "x" }))
                        |> message (HistoryResponseFixtures.user "s" "x" None 1L "kept")
                        |> message (HistoryResponseFixtures.user "s" "y" (Some "x") 2L "abandoned")
                        // Another window rewound to x and continued with n while this one was away.
                        |> message (HistoryResponseFixtures.user "s" "n" (Some "x") 3L "newer")

                    Expect.equal
                        (state.records["s"] |> SessionRecords.chain |> List.map _.id)
                        [ "x"; "n" ]
                        "the newest branch is the path"

                    Expect.isFalse (state.conversations["main"].items.ContainsKey "input:y") "the abandoned row is gone"
                    Expect.isTrue (state.conversations["main"].items.ContainsKey "input:n") "the newer row is shown"

                testCase "newest-first history repair preserves live tasks and resumes at the published cursor"
                <| fun () ->
                    let step event = ClientTransition.update 0L event
                    let receive frame = step (ClientEvent.Received frame)
                    let push event = receive (ServerFrame.Event event)

                    let head revision position =
                        push (
                            HostEvent.Session
                                { session with
                                    revision = revision
                                    head = Some(string position)
                                }
                        )

                    let repair revision position state =
                        let offline, _ = step (ClientEvent.Disconnected "connection closed") state
                        let online, _ = step ClientEvent.Reconnected offline
                        head revision position online

                    let page snapshot messages tasks cursor (state, effects) =
                        let id, _ = historyRequest effects

                        let data =
                            {
                                snapshot = Some snapshot
                                messages = messages
                                tasks = tasks
                                cursor = cursor
                            }

                        receive (ServerFrame.Reply(id, HostReply.History("s", HistoryReply.Conversation data))) state

                    let user position =
                        let parent = if position = 1L then None else Some(string (position - 1L))
                        HistoryResponseFixtures.user "s" (string position) parent position "record"

                    let spec = HistoryResponseFixtures.call "call" "shell" "{}"
                    let assistant = HistoryResponseFixtures.assistant "s" "2" (Some "1") 2L "" [ spec ]
                    let started = HistoryResponseFixtures.started "s" "3" (Some "2") 3L spec.id "task"

                    let waiting =
                        HistoryResponseFixtures.task "s" "task" spec.id "shell" TaskRunState.Waiting

                    let outcome = HistoryResponseFixtures.outcome OutcomeKind.Returned "live completion"

                    let settled =
                        { waiting with
                            state = TaskRunState.Done outcome
                        }

                    let initial =
                        ClientState.create "/project" "main"
                        |> head 1L 1L
                        |> page 1L [ user 1L ] [] None
                        |> fst
                        |> ClientConversations.add
                            "main"
                            (ClientConversations.item
                                "local"
                                ItemKind.Notice
                                "Local"
                                ""
                                ClientItemSource.Local
                                ItemState.None)
                        |> withEditor (EditorKey.Message "main") (TextEditor "unsent draft")

                    for newest in [ 3L; 35L ] do
                        let newer = List.init (int newest - 3) (fun index -> newest - int64 index)

                        let published =
                            (repair 2L newest initial, newer)
                            ||> List.fold (fun state position ->
                                page newest [ user position ] [] (Some(string position)) state)

                        let partial, effects = page newest [ started ] [ waiting ] (Some "3") published

                        Expect.isFalse
                            (partial.records["s"].messages.ContainsKey "3")
                            "a short batch waits for its older page"

                        let live, _ = push (HostEvent.Task settled) partial

                        let remaining =
                            if newer.IsEmpty then
                                live, effects
                            else
                                Expect.isTrue
                                    (live.records["s"].messages.ContainsKey(string newest))
                                    "the bounded batch already published the head"

                                let resumed = repair 3L newest live
                                let _, query = historyRequest (snd resumed)
                                Expect.equal query.after (Some 1L) "repair keeps its initial lower bound"
                                Expect.equal query.cursor (Some "4") "retry skips the published batch"
                                page newest [ started ] [ waiting ] (Some "3") resumed

                        let completed, _ = page newest [ assistant ] [] None remaining
                        let view = ClientState.conversation completed

                        let expected =
                            [ "input:1"; "call:2/call" ]
                            @ (newer |> List.rev |> List.map (fun position -> $"input:{position}"))
                            @ [ "local" ]

                        Expect.equal
                            (Seq.toList view.timeline.Order)
                            expected
                            "rows appear once in order before the existing local tail"

                        Expect.equal
                            view.items["call:2/call"].text
                            "live completion"
                            "the retained page cannot regress the Task"

                        Expect.equal view.historyThrough (Some newest) "the watermark covers the completed gap"
                        Expect.isNone view.historyRepair "the repair cursor retires"
                        Expect.equal (ClientState.composerEditor completed).Text "unsent draft" "the draft stays intact"

                testCase "cut tool output is partial and history restores the Calls of its tasks"
                <| fun () ->
                    let cut =
                        { HistoryResponseFixtures.outcome OutcomeKind.Returned "first 4 KiB" with
                            complete = false
                        }

                    let assistant =
                        HistoryResponseFixtures.assistant
                            "s"
                            "a"
                            None
                            1L
                            ""
                            [
                                HistoryResponseFixtures.call "c1" "run" "{}"
                                HistoryResponseFixtures.call "c2" "run" "{}"
                            ]

                    let items =
                        RecordProjection.items
                            [ assistant; HistoryResponseFixtures.finished "s" "r" (Some "a") 2L "c1" cut ]
                            []

                    Expect.equal
                        (items |> List.find (fun item -> item.id = "call:a/c1") |> _.availability)
                        (Some ContentAvailability.Chunked)
                        "a cut result is not exact"

                    let initial, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session { session with head = Some "a" })))
                            (ClientState.create (absolutePath "/project") "main")

                    let id, _ = historyRequest effects

                    let waiting = HistoryResponseFixtures.task "s" "t2" "c2" "run" TaskRunState.Waiting

                    let loaded, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.History("s", HistoryResponseFixtures.page [ assistant ] [ waiting ] None)
                                )
                            ))
                            initial

                    Expect.equal
                        (ClientState.call "s" (CallRef.Call "a/c2") loaded |> Option.map _.state)
                        (Some CallRunState.Blocked)
                        "a task waiting for approval restores its Call from history"

                testCase "reused provider call IDs keep task outcomes and approval in their issuing turns"
                <| fun () ->
                    let call = HistoryResponseFixtures.call "same" "run" "{}"
                    let oldTurn = HistoryResponseFixtures.assistant "s" "old" None 1L "" [ call ]

                    let reply =
                        HistoryResponseFixtures.started "s" "reply" (Some "old") 2L "same" "old-task"

                    let newTurn =
                        HistoryResponseFixtures.assistant "s" "new" (Some "reply") 3L "" [ call ]

                    let outcome = HistoryResponseFixtures.outcome OutcomeKind.Returned "older result"

                    let oldTask =
                        HistoryResponseFixtures.task "s" "old-task" "same" "run" (TaskRunState.Done outcome)

                    let newTask =
                        HistoryResponseFixtures.task "s" "new-task" "same" "run" TaskRunState.Waiting

                    let receive notification state =
                        ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

                    let state, effects =
                        ClientState.create "/project" "main"
                        |> ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Event(HostEvent.Session { session with head = Some "new" })
                            ))

                    let id, _ = historyRequest effects

                    let state =
                        state
                        |> receive (
                            ServerFrame.Reply(
                                id,
                                HostReply.History(
                                    "s",
                                    HistoryResponseFixtures.page [ oldTurn; reply; newTurn ] [ oldTask; newTask ] None
                                )
                            )
                        )

                    let view = ClientState.conversation state

                    Expect.equal
                        view.items["call:old/same"].text
                        "older result"
                        "the retained reply owns the older outcome"

                    Expect.equal
                        view.items["call:new/same"].state
                        ItemState.Blocked
                        "the current item uses the waiting task"

                    Expect.equal
                        (ClientState.call "s" (CallRef.Call "old/same") state |> Option.bind _.result)
                        (Some "older result")
                        "Call details use the exact task"

                    Expect.isNone
                        (ClientState.userApprovalCall "old/same" state)
                        "a settled Call cannot authorize the newer task"

                    Expect.isSome (ClientState.userApprovalCall "new/same" state) "the question names the waiting Call"

                testCase "live tool results and reused call IDs agree with replaying the retained chain"
                <| fun () ->
                    let spec = HistoryResponseFixtures.call "same" "run" "{}"
                    let first = HistoryResponseFixtures.assistant "s" "first" None 1L "" [ spec ]

                    let started =
                        HistoryResponseFixtures.started "s" "started" (Some "first") 2L "same" "old-task"

                    let second =
                        HistoryResponseFixtures.assistant "s" "second" (Some "started") 3L "" [ spec ]

                    let outcome = HistoryResponseFixtures.outcome OutcomeKind.Returned "older result"

                    let old =
                        HistoryResponseFixtures.task "s" "old-task" "same" "run" (TaskRunState.Done outcome)

                    let current =
                        HistoryResponseFixtures.task "s" "new-task" "same" "run" TaskRunState.Waiting

                    let receive event state =
                        ClientTransition.update 0L (ClientEvent.Received(ServerFrame.Event event)) state
                        |> fst

                    let state =
                        ClientState.create "/project" "main"
                        |> receive (HostEvent.Session { session with head = Some "first" })
                        |> receive (HostEvent.Message first)
                        |> receive (HostEvent.Message started)
                        |> receive (HostEvent.Message second)
                        |> receive (HostEvent.Task current)
                        |> receive (HostEvent.Task old)

                    let expected =
                        RecordProjection.items [ first; started; second ] [ current; old ]
                        |> List.map (fun item -> item.id, (item.state, item.text))
                        |> Map.ofList

                    let actual =
                        (ClientState.conversation state).items
                        |> Map.map (fun _ item -> item.state, item.text)

                    Expect.equal actual expected "each incremental update preserves the full projection"

                testCase "leaving a shared host with running work asks whether to keep or stop it"
                <| fun () ->
                    let receive notification state =
                        ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

                    let attached state =
                        state
                        |> receive (ServerFrame.Event(HostEvent.Host { instance = session.instance }))
                        |> receive (
                            ServerFrame.Event(
                                HostEvent.Session
                                    { session with
                                        state = SessionRunState.Running
                                    }
                            )
                        )

                    let shared = ClientState.create (absolutePath "/project") "main" |> attached

                    let asked, effects = apply ClientAction.Quit shared

                    Expect.equal
                        (asked.panel |> Option.map _.name)
                        (Some PanelKind.Leave)
                        "running work opens the prompt"

                    Expect.isFalse (List.contains ClientEffect.Quit effects) "the prompt does not quit yet"

                    let _, kept =
                        apply
                            (ClientAction.PanelMessage(asked.panel.Value.scope, PanelMsg.Leave(LeaveMsg.Leave false)))
                            asked

                    Expect.equal kept [ ClientEffect.Quit ] "keeping the work only leaves"

                    let _, stopped =
                        apply
                            (ClientAction.PanelMessage(asked.panel.Value.scope, PanelMsg.Leave(LeaveMsg.Leave true)))
                            asked

                    Expect.equal
                        stopped
                        [ ClientEffect.QuitAgent true ]
                        "the client shuts down the host to stop background tasks before leaving"

                    let idle =
                        shared
                        |> receive (
                            ServerFrame.Event(
                                HostEvent.Session
                                    { session with
                                        state = SessionRunState.Idle
                                    }
                            )
                        )

                    let _, quiet = apply ClientAction.Quit idle
                    Expect.equal quiet [ ClientEffect.Quit ] "without running work the client leaves directly"

                testCase "an excerpt reaches the draft after the Item panel returns to a covered page"
                <| fun () ->
                    let step action state =
                        ClientTransition.update 0L (ClientEvent.Act action) state |> fst

                    let item =
                        ClientState.create (absolutePath "/project") "main"
                        |> step (ClientAction.OpenPanel PanelKind.Close)
                        |> step (ClientAction.OpenPanel PanelKind.Item)

                    let quoted =
                        item
                        |> step (
                            ClientAction.PanelGesture(
                                item.panel.Value.scope,
                                [ ClientAction.ClosePanel; ClientAction.InsertComposerText "> excerpt\n" ]
                            )
                        )

                    Expect.equal (quoted.panel |> Option.map _.name) (Some PanelKind.Close) "the covered page returns"
                    Expect.equal (ClientState.composerEditor quoted).Text "> excerpt\n" "the action inserts the excerpt"

                    let typed =
                        quoted
                        |> step ClientAction.ClosePanel
                        |> step ClientAction.OpenShortcuts
                        |> step (ClientAction.TypeComposerText "!")

                    Expect.equal
                        (ClientState.composerEditor typed).Text
                        "> excerpt\n!"
                        "typing dismisses inline help and preserves the editing key"

                    Expect.isFalse typed.interaction.shortcutsOpen "the inline tray closes on editing"

                testCase "reference completion retains matching paths during debounce and replaces them on reply"
                <| fun () ->
                    let step event state = ClientTransition.update 0L event state

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> step (ClientEvent.Act(ClientAction.SetEditor(EditorKey.Message "main", TextEditor("see "))))
                        |> fst

                    let typeText part =
                        step (ClientEvent.Act(ClientAction.TypeComposerText part))

                    let tray state =
                        let palette = TerminalTheme.createForBackground None

                        let view =
                            ComposerTray.referenceView palette 60 state.interaction.reference.Value state ignore

                        let buffer = ClientAvatarFixture.draw 60 6 view
                        [ for row in 0..5 -> buffer.RowText row ] |> String.concat "\n"

                    let search query delay =
                        function
                        | [ ClientEffect.SearchPaths(id, directory, actual, delayMs) ] ->
                            Expect.equal directory (absolutePath "/project") "search uses the conversation directory"
                            Expect.equal actual query "search uses the current token"
                            Expect.equal delayMs delay "search uses the expected delay"
                            id
                        | effects -> failtestf "Expected one local search effect, got %O" effects

                    let opened, opening = initial |> typeText "@"
                    let openingId = search "" 0 opening
                    Expect.stringContains (tray opened) "Searching paths…" "the first path search is pending"

                    let opened, _ =
                        opened
                        |> step (ClientEvent.PathsFound(openingId, [ "src/Net.fs"; "docs/Note.md" ]))

                    let first, firstEffects = opened |> typeText "n"
                    let firstId = search "n" 120 firstEffects
                    let typed, typingEffects = first |> typeText "o"
                    let typedId = search "no" 120 typingEffects

                    let stale, _ = typed |> step (ClientEvent.PathsFound(firstId, [ "old.txt" ]))

                    Expect.equal
                        (ComposerTray.referenceCandidates stale)
                        [ "docs/Note.md" ]
                        "the retained paths are filtered by the current query, ignoring stale replies"

                    Expect.stringContains (tray stale) "docs/Note.md" "the retained match is visible before the reply"
                    Expect.isFalse ((tray stale).Contains "Searching paths…") "the match takes the place of status text"

                    let unmatched, unmatchedEffects = stale |> typeText "z"
                    let unmatchedId = search "noz" 120 unmatchedEffects
                    let late, _ = unmatched |> step (ClientEvent.PathsFound(typedId, []))
                    let pending = tray late
                    Expect.stringContains pending "Searching paths…" "stale replies leave the current search pending"
                    Expect.isFalse (pending.Contains "No matching paths") "an empty cached filter is provisional"

                    let settled, _ = late |> step (ClientEvent.PathsFound(unmatchedId, []))

                    Expect.stringContains
                        (tray settled)
                        "No matching paths"
                        "the current empty result settles the search"

                    for accept in [ ClientAction.ComposerEnter; ClientAction.ComposerTab ] do
                        let completed, effects = step (ClientEvent.Act accept) stale
                        Expect.isEmpty effects "the retained candidate can be accepted before the reply"

                        Expect.equal
                            (ClientState.composerEditor completed).Text
                            "see @docs/Note.md "
                            "inserts the visible path"

                    let empty, _ = typed |> step (ClientEvent.PathsFound(typedId, []))

                    let refreshed, refreshEffects =
                        empty |> step (ClientEvent.Act ClientAction.ComposerEnter)

                    let refreshId = search "no" 0 refreshEffects
                    Expect.notEqual refreshId typedId "refresh owns a new search"

                    Expect.stringContains
                        (tray refreshed)
                        "Searching paths…"
                        "refresh marks an empty cache pending again"

                    let moved, _ =
                        refreshed
                        |> step (ClientEvent.Act(ClientAction.SetBinding(Some(absolutePath "/other"), None, None)))

                    let wrongDirectory, _ =
                        moved |> step (ClientEvent.PathsFound(refreshId, [ "old.txt" ]))

                    Expect.isEmpty
                        (ComposerTray.referenceCandidates wrongDirectory)
                        "directory changes retire the search"

                    let switchedTray, _ =
                        refreshed
                        |> step (ClientEvent.Act ClientAction.OpenShortcuts)
                        |> fst
                        |> step (ClientEvent.PathsFound(refreshId, [ "docs/note.txt"; "notes/" ]))

                    Expect.equal
                        switchedTray.interaction.shortcutsOpen
                        true
                        "a late reference reply cannot replace Shortcuts"

                    Expect.isNone switchedTray.interaction.reference "only one tray owns the composer"

                    let found, _ =
                        refreshed
                        |> step (ClientEvent.PathsFound(refreshId, [ "docs/note.txt"; "notes/" ]))

                    Expect.equal
                        (ComposerTray.referenceCandidates found)
                        [ "docs/note.txt"; "notes/" ]
                        "current paths are offered"

                    let completed, effects =
                        found
                        |> step (ClientEvent.Act(ClientAction.CompleteReference(refreshId, "docs/note.txt")))

                    Expect.isEmpty effects "completion needs no host request"

                    Expect.equal
                        completed.interaction.editors[EditorKey.Message "main"].Text
                        "see @docs/note.txt "
                        "the typed query is replaced by the path"

                    Expect.isNone completed.panel "the picker closes"
                    Expect.isNone completed.interaction.reference "the insertion origin is consumed"

                testCase "reference completion restores the covered docked gate"
                <| fun () ->
                    let step event state = ClientTransition.update 0L event state

                    let act action = step (ClientEvent.Act action)
                    let initial = ClientState.create (absolutePath "/project") "main"

                    for kind in [ PanelKind.Question; PanelKind.Rename; PanelKind.Rewind; PanelKind.Close ] do
                        let gate, _ = act (ClientAction.OpenPanel kind) initial

                        let picker, effects = act (ClientAction.TypeComposerText "@") gate

                        let searchId =
                            effects
                            |> List.pick (function
                                | ClientEffect.SearchPaths(id, _, _, _) -> Some id
                                | _ -> None)

                        Expect.equal picker.panel gate.panel "the gate retains its page identity and state"

                        Expect.equal picker.coveredPanels gate.coveredPanels "references leave the covered stack alone"

                        let dismissed, _ = act ClientAction.ComposerDismiss picker
                        Expect.equal dismissed.panel gate.panel "Esc preserves the original gate"

                        let available, _ = step (ClientEvent.PathsFound(searchId, [ "doc.txt" ])) picker

                        let completed, _ = act ClientAction.ComposerEnter available
                        Expect.equal completed.panel gate.panel "completion preserves the original gate"

                        Expect.equal
                            (ClientState.composerEditor completed).Text
                            "@doc.txt "
                            "the selected path is inserted"

                testCase "local path search is relative, case-insensitive, and skips generated directories"
                <| fun () ->
                    let root =
                        System.IO.Path.Combine(
                            System.IO.Path.GetTempPath(),
                            "galatea-paths-" + Guid.NewGuid().ToString "N"
                        )

                    try
                        for path in [ "src/Note.fs"; "node_modules/note.js"; ".git/note"; "notes/a.txt" ] do
                            let file = System.IO.Path.Combine(root, path)

                            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName file |> nonNull)
                            |> ignore

                            System.IO.File.WriteAllText(file, "")

                        Expect.equal
                            (LocalPaths.find root "note" System.Threading.CancellationToken.None)
                            [ "notes/"; "notes/a.txt"; "src/Note.fs" ]
                            "matches are relative and generated directories are not searched"

                        Expect.isEmpty
                            (LocalPaths.find
                                (System.IO.Path.Combine(root, "missing"))
                                ""
                                System.Threading.CancellationToken.None)
                            "a missing directory lists nothing"
                    finally
                        System.IO.Directory.Delete(root, true)

                testCase "search reveal and return preserve the originating panel and draft without host callbacks"
                <| fun () ->
                    let step action state =
                        ClientTransition.update 0L (ClientEvent.Act action) state |> fst

                    let initial, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                            (ClientState.create (absolutePath "/project") "main")

                    let opened =
                        initial
                        |> step (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("unsent")))
                        |> step (ClientAction.OpenPanel PanelKind.Hub)

                    let revealed =
                        opened
                        |> step (ClientAction.RevealSearchResult(HistoryTarget.recordOnly (RecordId.create "record")))

                    Expect.isNone revealed.panel "revealing closes the panel"

                    Expect.isSome
                        (FocusReturns.search revealed.interaction.focusReturns)
                        "return state is captured atomically"

                    let returned = revealed |> step ClientAction.ReturnToSearch

                    Expect.equal
                        (returned.panel |> Option.map _.name)
                        (Some PanelKind.Hub)
                        "return restores the source panel"

                    Expect.isNone (FocusReturns.search returned.interaction.focusReturns) "return state is consumed"

                    Expect.equal
                        returned.interaction.editors[(EditorKey.Message "main")].Text
                        "unsent"
                        "navigation preserves the draft"

                    let switched =
                        revealed
                        |> step (ClientAction.NewSession "other")
                        |> step ClientAction.ReturnToSearch

                    Expect.equal switched.selected "other" "an obsolete return cannot switch a new conversation"
                    Expect.isNone switched.panel "an obsolete return cannot restore another panel"

                testCase "ended Session admission preserves the composer across submission paths"
                <| fun () ->
                    let state = ClientState.create (absolutePath "/project") "main"

                    let state, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Session
                                        { session with
                                            state = SessionRunState.Closed
                                        }
                                )
                            ))
                            state

                    let state, _ =
                        apply (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("keep this draft"))) state

                    for rejected, effects in
                        [
                            apply ClientAction.ComposerEnter state
                            ClientDrafts.beginMessage
                                state.selected
                                "direct"
                                "keep this draft"
                                MessageOrigin.Composer
                                state
                        ] do
                        Expect.isEmpty effects "ended Sessions never send a message"

                        Expect.equal
                            rejected.interaction.editors[(EditorKey.Message "main")].Text
                            "keep this draft"
                            "refusal preserves the draft"

                        Expect.isSome (CommandRegistry.messageReason rejected) "the hint shares the admission rule"

                testCase "reconnect handles deleted sessions and racing detail reads"
                <| fun () ->
                    let update event = ClientTransition.update 0L event

                    let push value =
                        update (ClientEvent.Received(ServerFrame.Event(HostEvent.Session value)))

                    let seeded, _ = ClientState.create (absolutePath "/project") "main" |> push session

                    let seeded, _ =
                        update
                            (ClientEvent.Received(ServerFrame.Reply("not-pending", HostReply.Deleted("s", 1))))
                            seeded

                    Expect.isTrue (seeded.sessions.entries.ContainsKey "s") "foreign deletion has no authority"
                    let offline, _ = update (ClientEvent.Disconnected "gap") seeded
                    let connected, refresh = update ClientEvent.Reconnected offline
                    let waiting, more = update ClientEvent.Tick connected

                    let id =
                        refresh @ more
                        |> List.pick (function
                            | ClientEffect.Send(Request.GetSession(id, "s")) -> Some id
                            | _ -> None)

                    Expect.isNone
                        (ClientState.desiredSubscription waiting)
                        "known IDs await lookup before reconnect subscribes"

                    let missing =
                        {
                            owner = ProblemOwner.Request id
                            code = ProblemCode.NotFound
                            text = "Session is unavailable."
                        }

                    let greeted, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Host
                                        {
                                            instance = session.instance

                                        }
                                )
                            ))
                            waiting

                    let failed, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Problem
                                    { missing with
                                        code = ProblemCode.Unavailable
                                    }
                            ))
                            greeted

                    Expect.isNone
                        (ClientState.desiredSubscription failed)
                        "temporary failure keeps the subscription paused"

                    let retrying, effects = apply ClientAction.RefreshSelectedSessionMetadata failed

                    let retry =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.GetSession(id, "s")) -> Some id
                            | _ -> None)

                    let refreshed, _ =
                        update
                            (ClientEvent.Received(ServerFrame.Reply(retry, HostReply.SessionDetail(session))))
                            retrying

                    Expect.equal
                        (ClientState.desiredSubscription refreshed)
                        (Some "s")
                        "same-host retry restores subscription"

                    let removed, _ = update (ClientEvent.Received(ServerFrame.Problem missing)) waiting
                    Expect.isFalse (removed.sessions.entries.ContainsKey "s") "deleted detail removed"
                    Expect.isFalse (removed.conversations.ContainsKey "main") "deleted view retired"
                    Expect.isNone (ClientState.conversation removed).session "selection is a new draft"
                    Expect.notEqual removed.selected "main" "fresh selector"

                    let latest =
                        { session with
                            revision = 2L
                            title = Some "latest"
                            head = Some "new-head"
                        }

                    let active, _ = push latest waiting

                    let result, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(id, HostReply.SessionDetail({ session with revision = 1L }))
                            ))
                            active

                    let retained, _ = update (ClientEvent.Received(ServerFrame.Problem missing)) active

                    Expect.equal
                        (retained.sessions.detail "s").Value
                        latest
                        "an intervening publication supersedes an old not_found"

                    Expect.isFalse (retained.pending.ContainsKey id) "the stale error settles the read"

                    let readFirst, _ =
                        update (ClientEvent.Received(ServerFrame.Reply(id, HostReply.SessionDetail(latest)))) waiting

                    let confirmed, _ = push session readFirst

                    Expect.equal
                        (confirmed.sessions.detail "s").Value
                        latest
                        "an older subscription baseline preserves the newer read"

                    Expect.isTrue (confirmed.sessions.live "s") "baseline still confirms the live subscription"

                    Expect.equal (result.sessions.detail "s").Value latest "late detail cannot roll back title or head"
                    Expect.isFalse (result.pending.ContainsKey id) "stale receipt still completes the read"

                testCase "unchanged long title closes without renaming"
                <| fun () ->
                    let title = String('x', 4097)
                    let state = ClientState.create (absolutePath "/project") "main"

                    let state, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Session
                                        { session with
                                            title = Some(title.Substring(0, 4096))
                                        }
                                )
                            ))
                            state

                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Rename) state

                    let closed, effects =
                        apply
                            (ClientAction.PanelMessage(opened.panel.Value.scope, PanelMsg.Rename RenameMsg.Submit))
                            opened

                    Expect.isNone closed.panel "Enter closes the unchanged editor"

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Rename _) -> true
                             | _ -> false))
                        "no write"

                testCase "a newer metadata response survives an older intervening live snapshot"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let seeded, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                            initial

                    let offline, _ =
                        (ClientTransition.update 0L) (ClientEvent.Disconnected "gap") seeded

                    let reconnect, requests =
                        (ClientTransition.update 0L) ClientEvent.Reconnected offline

                    let id =
                        requests
                        |> List.pick (function
                            | ClientEffect.Send(Request.GetSession(id, _)) -> Some id
                            | _ -> None)

                    let live =
                        { session with
                            state = SessionRunState.Running
                        }

                    let withLive, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session live)))
                            reconnect

                    let newest =
                        { live with
                            revision = live.revision + 1L
                            state = SessionRunState.Closed
                        }


                    let updated, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Reply(id, HostReply.SessionDetail(newest))))
                            withLive

                    Expect.equal
                        (updated.sessions.detail "s").Value.state
                        SessionRunState.Closed
                        "a live event does not cancel a fresher query"

                testCase "disconnect labels provisional output as incomplete and committed text replaces it"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let seeded, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                            initial

                    let streamed, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("s", Some "turn", false, "before"))))
                            seeded

                    let offline, _ =
                        (ClientTransition.update 0L) (ClientEvent.Disconnected "lost") streamed

                    let partial = offline.conversations["main"].items["stream:turn"]
                    Expect.equal partial.availability (Some ContentAvailability.Partial) "loss is explicit"
                    Expect.stringContains partial.label "incomplete" "the visible label identifies the gap"
                    let online, _ = (ClientTransition.update 0L) ClientEvent.Reconnected offline

                    let late, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("s", Some "turn", false, "after"))))
                            online

                    Expect.equal
                        late.conversations["main"].items[partial.id].text
                        "before"
                        "disjoint fragments are not joined"

                    let complete, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(HistoryResponseFixtures.reply "s" "turn" 10L "before missing after"))
                            late

                    Expect.equal
                        complete.conversations["main"].items[partial.id].text
                        "before missing after"
                        "retained reply repairs the gap"

                    Expect.equal
                        complete.conversations["main"].items[partial.id].label
                        "Assistant"
                        "incomplete warning clears with confirmation"

                testCase "typed Session filters round-trip with explicit wire defaults"
                <| fun _ ->
                    let decode raw =
                        match Protocol.decode 4096 raw with
                        | Ok(Request.Sessions(_, query)) -> query
                        | result -> failtestf "Expected typed Sessions query: %O" result

                    Expect.equal
                        (decode (
                            TestJson.currentFrame
                                """{"type":"request","id":"defaults","op":"session.list","args":{"include_ended":false,"attention_only":false}}"""
                        ))
                        SessionsQuery.empty
                        "omitted filters use documented defaults"

                    for name in [ "query"; "directory"; "state"; "session_id"; "cursor" ] do
                        Expect.equal
                            (Protocol.decode
                                4096
                                (sprintf
                                    """{"v":%d,"type":"request","op":"session.list","id":"nulls","args":{"include_ended":false,"attention_only":false,"%s":null}}"""
                                    FrameCodec.version
                                    name))
                            (Error
                                {
                                    owner = ProblemOwner.Request "nulls"
                                    code = ProblemCode.InvalidRequest
                                    text = "$.args." + name + " has the wrong value type"
                                })
                            "requests omit absent optional text instead of sending null"

                    let filters =
                        {
                            session_id = Some "session"
                            query = Some "hello"
                            directory = Some(absolutePath "/project")
                            state = Some SessionRunState.Idle
                            include_ended = true
                            attention_only = true
                            cursor = Some "next-page"
                            page_size = Some 17
                        }

                    let encoded = ClientProtocol.encode (Request.Sessions("filters", filters))
                    Expect.equal (decode encoded) filters "every stable filter survives both codecs"

                    Expect.equal
                        (decode (
                            TestJson.currentFrame
                                """{"type":"request","id":"false","op":"session.list","args":{"include_ended":false,"attention_only":false,"query":""}}"""
                        ))
                        SessionsQuery.empty
                        "explicit false flags and an empty query select the unfiltered listing"

                    for fields in
                        [
                            "\"query\":7"
                            "\"directory\":true"
                            "\"state\":[]"
                            "\"session_id\":{}"
                            "\"cursor\":false"
                            "\"include_ended\":null"
                            "\"attention_only\":\"true\""
                            "\"page_size\":null"
                            "\"page_size\":0"
                            "\"page_size\":101"
                            "\"page_size\":1.5"
                            "\"unknown\":true"
                        ] do
                        Expect.isError
                            (Protocol.decode 4096 ("{\"kind\":\"sessions\",\"id\":\"invalid\"," + fields + "}"))
                            "malformed stable fields fail at the protocol boundary"

                testCase "the complete transition owns navigation shell history and Git refresh decisions"
                <| fun _ ->
                    let editor = TextEditor "draft"

                    let created =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let initial =
                        { created with
                            conversations =
                                created.conversations
                                |> Map.change
                                    "main"
                                    (Option.map (fun view ->
                                        { view with
                                            shellHistory = [ "ls"; "pwd" ]
                                        }))
                            interaction =
                                { created.interaction with
                                    terminal =
                                        { created.interaction.terminal with
                                            FocusedKey = "main:message"
                                            FocusedRegion = "composer"
                                        }
                                }
                        }

                    let transition event state = ClientTransition.update 0L event state

                    let opened, _ =
                        transition (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status)) initial

                    let returned, _ = transition (ClientEvent.Act ClientAction.ClosePanel) opened

                    Expect.equal
                        returned.interaction.terminal.FocusedKey
                        "main:message"
                        "focus returns through the shared entry"

                    Expect.equal
                        returned.interaction.editors[(EditorKey.Message "main")].Text
                        "draft"
                        "navigation preserves the editor"

                    let running, effects = Composer.runShell "shell" "pwd" returned

                    Expect.equal
                        running.conversations["main"].shellHistory
                        [ "pwd"; "ls" ]
                        "history commits before execution"

                    Expect.equal
                        initial.conversations["main"].shellHistory
                        [ "ls"; "pwd" ]
                        "input snapshot is immutable"

                    Expect.exists
                        effects
                        (function
                        | ClientEffect.RunShell _ -> true
                        | _ -> false)
                        "execution remains an effect"

                    let shellItem = (ClientState.conversation running).items["shell:shell"]

                    Expect.equal
                        shellItem.shell
                        (Some(ShellMetadata.Running "pwd"))
                        "the running item carries its command"

                    let refused, effects = Composer.runShell "another" "echo" running

                    Expect.isEmpty effects "a refused command has no execution"

                    Expect.equal
                        refused.conversations["main"].shellHistory
                        [ "pwd"; "ls" ]
                        "refusal does not enter history"

                    let bound, effects =
                        transition (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session))) initial

                    let reads =
                        effects
                        |> List.choose (function
                            | ClientEffect.ReadGitBranch(target, _, directory) -> Some(target, directory)
                            | _ -> None)

                    Expect.equal
                        reads
                        [ "main", (absolutePath "/project") ]
                        "new selected binding requests Git metadata once"

                    let _, sameEffects =
                        transition (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session))) bound

                    Expect.isEmpty sameEffects "unchanged target does not repeat refresh"

                    let _, backgroundEffects =
                        transition
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Session
                                        { session with
                                            session = "background"
                                            selector = "background"
                                        }
                                )
                            ))
                            bound

                    Expect.isEmpty backgroundEffects "background binding does not refresh the selected directory"

                testCase "cancellation admission follows pending requests across receipts and reconnect"
                <| fun _ ->
                    let running =
                        { session with
                            state = SessionRunState.Running
                        }

                    let initial = ClientState.create (absolutePath "/project") "main"

                    let online, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session running)))
                            initial

                    let requested, effects = apply ClientAction.StopAgent online

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(ControlRequest(id, _)) -> Some id
                            | _ -> None)

                    Expect.isTrue (ClientState.hasPendingCancel "main" requested) "one admission is outstanding"
                    let _, repeated = apply ClientAction.StopAgent requested
                    Expect.isEmpty repeated "repeated interruption does not duplicate pending admission"

                    let accepted, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.Accepted(AdmissionKind.Control, "s", "cancel-input", 1L)
                                )
                            ))
                            requested

                    Expect.isFalse (ClientState.hasPendingCancel "main" accepted) "receipt retires admission tracking"

                    let offline, _ =
                        (ClientTransition.update 0L) (ClientEvent.Disconnected "cancel send lost") requested

                    let offlineObservation, noSend = apply ClientAction.StopAgent offline
                    Expect.isEmpty noSend "disconnected interruption sends nothing"

                    Expect.isFalse
                        (ClientState.hasPendingCancel "main" offlineObservation)
                        "a refused local send cannot latch cancellation"

                    let reconnected, _ =
                        (ClientTransition.update 0L) ClientEvent.Reconnected offlineObservation

                    let refreshed, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session running)))
                            reconnected

                    let _, retry = apply ClientAction.StopAgent refreshed

                    Expect.exists
                        retry
                        (function
                        | ClientEffect.Send(ControlRequest _) -> true
                        | _ -> false)
                        "a still-running task can be interrupted again"

                testCase "disconnection before submission keeps the exact draft"
                <| fun _ ->
                    let editor = TextEditor("message")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let disconnected, _ =
                        (ClientTransition.update 0L) (ClientEvent.Disconnected "lost") initial

                    let rejected, effects =
                        ClientDrafts.submitDraft
                            "request"
                            "main"
                            (EditorKey.Message "main")
                            editor.Text
                            editor.Version
                            disconnected

                    Expect.isEmpty effects "local refusal sends nothing"

                    Expect.equal
                        rejected.interaction.editors[(EditorKey.Message "main")].Text
                        "message"
                        "draft is untouched"

                    Expect.isFalse (rejected.pending.ContainsKey "request") "request was not admitted locally"
                testCase "session switch does not retarget a submitted draft"
                <| fun _ ->
                    let editor = TextEditor("from main")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let switched, _ = apply (ClientAction.NewSession "other") initial

                    let submitted, effects =
                        ClientDrafts.submitDraft
                            "request"
                            "main"
                            (EditorKey.Message "main")
                            editor.Text
                            editor.Version
                            switched

                    let sent = message effects
                    Expect.equal (Message.selector sent) (Some "main") "original conversation owns the message"
                    Expect.equal submitted.pending["request"].target "main" "reply routing keeps original target"
                    Expect.equal submitted.selected "other" "navigation remains on the new conversation"

                    Expect.equal
                        submitted.interaction.editors[(EditorKey.Message "main")].Text
                        ""
                        "only original draft clears"

                    Expect.isFalse
                        (submitted.interaction.editors.ContainsKey(EditorKey.Message "other"))
                        "other draft is untouched"
                testCase "new input after submission survives uncertain admission recovery"
                <| fun _ ->
                    let editor = TextEditor("first")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let submitted, _ =
                        ClientDrafts.submitDraft
                            "request"
                            "main"
                            (EditorKey.Message "main")
                            editor.Text
                            editor.Version
                            initial

                    Expect.equal
                        submitted.interaction.editors[(EditorKey.Message "main")].Text
                        ""
                        "accepted draft clears"

                    let fresh =
                        submitted.interaction.editors[(EditorKey.Message "main")].Insert "second"

                    let typing = submitted |> withEditor (EditorKey.Message "main") fresh

                    let disconnected, effects =
                        (ClientTransition.update 0L) (ClientEvent.Disconnected "lost") typing

                    Expect.isEmpty effects "recovery is a pure state transition"

                    Expect.equal
                        disconnected.interaction.editors[(EditorKey.Message "main")].Text
                        "second"
                        "recovery does not move newer input"

                    Expect.equal
                        ((disconnected.recoveredDrafts |> List.find (fst >> (=) "request") |> snd).editor.Text)
                        "first"
                        "old text is separate"
                testCase "rejection retains submitted text beside later input"
                <| fun _ ->
                    let editor = TextEditor("first")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let submitted, _ =
                        ClientDrafts.submitDraft
                            "request"
                            "main"
                            (EditorKey.Message "main")
                            editor.Text
                            editor.Version
                            initial

                    let fresh =
                        submitted.interaction.editors[(EditorKey.Message "main")].Insert "second"

                    let typing = submitted |> withEditor (EditorKey.Message "main") fresh

                    let refused, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request "request"
                                        code = ProblemCode.Refused
                                        text = "refused"
                                    }
                            ))
                            typing

                    Expect.equal
                        refused.interaction.editors[(EditorKey.Message "main")].Text
                        "second"
                        "new input survives unchanged"

                    Expect.equal
                        ((refused.recoveredDrafts |> List.find (fst >> (=) "request") |> snd).editor.Text)
                        "first"
                        "submitted text stays recovered"

                    Expect.equal
                        ((refused.recoveredDrafts |> List.find (fst >> (=) "request") |> snd).admission)
                        AdmissionState.Refused
                        "refusal is distinct from unknown"
                testCase "stale editor version keeps the already-edited draft without duplication"
                <| fun _ ->
                    let captured = TextEditor("first")
                    let edited = captured.Insert " more"

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") edited

                    let submitted, effects =
                        ClientDrafts.submitDraft
                            "request"
                            "main"
                            (EditorKey.Message "main")
                            captured.Text
                            captured.Version
                            initial

                    Expect.equal (message effects).text "first" "captured snapshot is the submitted message"

                    Expect.equal
                        submitted.interaction.editors[(EditorKey.Message "main")].Text
                        "first more"
                        "newer draft is untouched"

                    let refused, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request "request"
                                        code = ProblemCode.Refused
                                        text = "refused"
                                    }
                            ))
                            submitted

                    Expect.equal
                        refused.interaction.editors[(EditorKey.Message "main")].Text
                        "first more"
                        "stale snapshot is not duplicated"
                testCase "rejection restores the exact submitted editor snapshot when no newer edit exists"
                <| fun _ ->
                    let editor = TextEditor("alpha beta").SetCursor(2).SetCursor(7, true)

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let submitted, _ =
                        ClientDrafts.submitDraft
                            "request"
                            "main"
                            (EditorKey.Message "main")
                            editor.Text
                            editor.Version
                            initial

                    let refused, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request "request"
                                        code = ProblemCode.Refused
                                        text = "refused"
                                    }
                            ))
                            submitted

                    let restored = refused.interaction.editors[(EditorKey.Message "main")]
                    Expect.equal restored.Text editor.Text "text restored"
                    Expect.equal restored.Cursor editor.Cursor "cursor restored"
                    Expect.equal restored.Selection editor.Selection "selection restored"
                    Expect.equal restored.Version editor.Version "undo history and version restored from snapshot"

                    Expect.isFalse
                        (refused.recoveredDrafts |> List.exists (fst >> (=) "request"))
                        "no duplicate recovery copy"
                testCase "offline retry explains the prerequisite and never sends"
                <| fun _ ->
                    let editor = TextEditor("request")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let submitted, _ =
                        ClientDrafts.submitDraft
                            "id"
                            "main"
                            (EditorKey.Message "main")
                            editor.Text
                            editor.Version
                            initial

                    let offline, _ =
                        (ClientTransition.update 0L) (ClientEvent.Disconnected "lost") submitted

                    let retrying, effects = apply (ClientAction.RetryPending "id") offline
                    Expect.isEmpty effects "offline retry does not transmit"
                    Expect.stringContains retrying.notice.Value "Reconnect" "prerequisite is explicit"

                    let reconnected, effects =
                        (ClientTransition.update 0L) ClientEvent.Reconnected retrying

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Message _) -> true
                             | _ -> false))
                        "reconnect never resends the message"

                    Expect.isTrue (reconnected.pending.ContainsKey "id") "original request identity remains available"
                testCase "capabilities keep the latest query and reject an old page"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ((initial.conversations["main"]) |> ConversationState.bind ("s"))
                                )
                        }

                    let first, effects = apply (ClientAction.OpenPanel PanelKind.Tools) initial

                    let firstId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(SettingsRequest(id, _)) -> Some id
                            | _ -> None)

                    let newer, effects = apply (ClientAction.RefreshCapabilities("file", None)) first

                    let newerId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(SettingsRequest(id, _)) -> Some id
                            | _ -> None)

                    use oldPage =
                        JsonDocument.Parse
                            """{"session_id":"s","entries":[{"name":"old","description":"","source":"Galatea","selected":false}],"cursor":"next"}"""

                    let stale, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", firstId, oldPage.RootElement)
                            ))
                            newer

                    Expect.equal stale.conversations["main"].capabilities.Value.query "file" "new query remains active"

                    Expect.isEmpty
                        stale.conversations["main"].capabilities.Value.entries
                        "old response cannot replace it"

                    use newPage =
                        JsonDocument.Parse
                            """{"session_id":"s","entries":[{"name":"new","description":"","source":"Galatea","selected":false}],"cursor":"next"}"""

                    let loaded, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", newerId, newPage.RootElement)
                            ))
                            stale

                    Expect.equal loaded.conversations["main"].capabilities.Value.entries.Length 1 "new query is loaded"

                    let pageRequest, effects =
                        apply (ClientAction.RefreshCapabilities("file", Some "next")) loaded

                    let pageId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(SettingsRequest(id, _)) -> Some id
                            | _ -> None)

                    use changed =
                        JsonDocument.Parse
                            """{"session_id":"other","entries":[{"name":"other","description":"","source":"Galatea","selected":false}]}"""

                    let rejected, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", pageId, changed.RootElement)
                            ))
                            pageRequest

                    Expect.isFalse (rejected.pending.ContainsKey pageId) "wrong Session ends the pending request"

                    Expect.equal
                        rejected.conversations["main"].capabilities.Value.notice
                        (Some Response.mismatch)
                        "wrong target is diagnosed"

                    let malformed = CapabilityPage.Draft([], None, Some [])

                    let rejected, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Reply(pageId, HostReply.Capabilities(malformed))))
                            pageRequest

                    Expect.equal
                        rejected.conversations["main"].capabilities.Value.status
                        CapabilityStatus.Failed
                        "a malformed continuation is refused"

                    Expect.equal
                        rejected.conversations["main"].capabilities.Value.entries.Length
                        1
                        "first page remains inspectable"

                testCase "a covered Tools panel cannot replace the active panel's draft catalog"
                <| fun () ->
                    let requestId effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Settings(id, SettingsRequest.Capabilities _)) -> Some id
                            | _ -> None)

                    let first, effects =
                        ClientState.create (absolutePath "/project") "main"
                        |> apply (ClientAction.OpenPanel PanelKind.Tools)

                    let oldId = requestId effects
                    let covered, _ = apply (ClientAction.OpenPanel PanelKind.Settings) first
                    let latest, effects = apply (ClientAction.OpenPanel PanelKind.Tools) covered
                    let latestId = requestId effects

                    Expect.notEqual
                        latest.panel.Value.scope
                        first.panel.Value.scope
                        "a new panel requested the same draft"

                    let reply id names =
                        ServerFrame.Reply(id, HostReply.Capabilities(CapabilityPage.Draft([], None, Some names)))
                        |> ClientEvent.Received
                        |> fun event state -> ClientTransition.update 0L event state |> fst

                    let stale = reply oldId [ "stale" ] latest

                    Expect.equal
                        (PanelRouter.activeRequest stale stale.panel.Value)
                        (Some latestId)
                        "the active request is still pending"

                    Expect.equal
                        (ClientState.conversation stale).capabilities.Value.baseline
                        DraftToolBaseline.Pending
                        "the covered panel cannot replace the baseline"

                    let loaded = reply latestId [ "current" ] stale

                    Expect.equal
                        (ClientState.conversation loaded).capabilities.Value.baseline
                        (DraftToolBaseline.Inherited [ "current" ])
                        "the matching draft and panel accept the reply"

                testCase "invalid capability pages preserve accepted entries and own their failure"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let entry: CapabilityEntry =
                        {
                            name = "known"
                            description = "accepted"
                            description_truncated = None
                            source = "Galatea"
                            selected = true
                        }

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { (initial.conversations["main"] |> ConversationState.bind "s") with
                                        capabilities =
                                            Some
                                                {
                                                    query = ""
                                                    entries = [ entry ]
                                                    cursor = Some "next"
                                                    sessionId = Some "s"
                                                    baseline = DraftToolBaseline.Pending
                                                    status = CapabilityStatus.Ready
                                                    notice = None
                                                }
                                    }
                                )
                        }

                    let initial =
                        { initial with
                            panelStack =
                                PanelStack.show (
                                    (ClientPanel.create (PanelId 1L) "main" (PanelPage.Tools ToolsModel.Empty)),
                                    []
                                )
                        }

                    let pending, effects =
                        apply (ClientAction.RefreshCapabilities("", Some "next")) initial

                    let requestId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(SettingsRequest(id, _)) -> Some id
                            | _ -> None)

                    use malformed =
                        JsonDocument.Parse """{"session_id":"s","version":"v1","entries":[]} """

                    let failed, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", requestId, malformed.RootElement)
                            ))
                            pending

                    Expect.equal
                        failed.conversations["main"].capabilities.Value.entries
                        [ entry ]
                        "malformed data preserves accepted entries"

                    Expect.equal
                        failed.conversations["main"].capabilities.Value.status
                        CapabilityStatus.Failed
                        "malformed data is not an empty success"

                    Expect.isSome
                        failed.conversations["main"].capabilities.Value.notice
                        "the response failure is visible"

                    Expect.isFalse (failed.pending.ContainsKey requestId) "invalid responses retire their requests"

                testCase "attention opens a server-filtered Sessions view and restores prior filters"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let initial, _ = apply (ClientAction.OpenPanel PanelKind.Hub) initial

                    let initial =
                        initial
                        |> ClientPanelUpdate.update (PanelAction.SetFieldText(FormField.HubQuery, "keep"))

                    let opened, effects = apply ClientAction.OpenAttention initial

                    let payload =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(_, body)) -> Some body
                            | _ -> None)

                    Expect.isTrue payload.attention_only "server filters before paging"
                    Expect.isNone payload.query "attention shows the full set"
                    let reopened, _ = apply ClientAction.ClosePanel opened
                    let restored = reopened.panel.Value.sessions.Value

                    Expect.equal (ClientState.pageText FormField.HubQuery "" reopened) "keep" "prior search is restored"

                    Expect.isFalse restored.attentionOnly "closing alert results restores the normal browser"

                    let normal, effects = apply (ClientAction.OpenPanel PanelKind.Hub) opened
                    Expect.isFalse normal.panel.Value.sessions.Value.attentionOnly "/resume opens ordinary results"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Sessions(_, query)) -> not query.attention_only
                             | _ -> false))
                        "/resume queries the ordinary listing from the alert browser"

                testCase "archived selection hydrates exact metadata before local shell use"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/client-cwd") "draft"
                    let selected, effects = apply (ClientAction.SelectSession "archived") initial

                    let requestId, payload =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.GetSession(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal payload "archived" "exact Session identity is queried"

                    Expect.equal
                        ((ClientState.conversation selected).Workdir(selected.sessions))
                        ""
                        "client cwd is not used as archived metadata"

                    Expect.isNone (ClientState.selectedSession selected) "metadata is pending"

                    let run state =
                        state
                        |> apply (ClientAction.SetShellMode true)
                        |> fst
                        |> apply (ClientAction.SetEditor(EditorKey.Shell state.selected, TextEditor "pwd"))
                        |> fst
                        |> apply ClientAction.ComposerEnter

                    let refused, shellEffects = run selected
                    Expect.isEmpty shellEffects "local command waits for the real directory"

                    Expect.stringContains
                        refused.notice.Value
                        "Refresh chat details"
                        "refusal explains the prerequisite"

                    let archived =
                        { session with
                            session = "archived"
                            selector = "archived"
                            state = SessionRunState.Closed
                            workspace = WorkspaceSnapshot.Dir((absolutePath "/archived-work"), SnapshotAccess.ReadWrite)
                        }


                    let hydrated, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Reply(requestId, HostReply.SessionDetail(archived))))
                            refused

                    Expect.equal
                        (WorkspaceSnapshot.directory (ClientState.selectedSession hydrated).Value.workspace
                         |> Option.get)
                        (absolutePath "/archived-work")
                        "snapshot is exact"

                    Expect.equal
                        ((ClientState.conversation hydrated).Workdir(hydrated.sessions))
                        (absolutePath "/archived-work")
                        "binding reaches conversation"

                    let _, shellEffects = run hydrated

                    Expect.isTrue
                        (shellEffects
                         |> List.exists (function
                             | ClientEffect.RunShell(_, _, directory, _, _) ->
                                 directory = (absolutePath "/archived-work")
                             | _ -> false))
                        "local command uses the archived Session directory"

                testCase "metadata queries reject snapshots without their required members"
                <| fun () ->
                    let selected, effects =
                        ClientState.create (absolutePath "/project") "draft"
                        |> apply (ClientAction.SelectSession "s")

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.GetSession(id, _)) -> Some id
                            | _ -> None)

                    let receive missing =
                        let root =
                            (TestJson.node (ServerFrame.Reply(id, HostReply.SessionDetail(session)))
                             |> nonNull)
                                .AsObject()

                        let detail = ((nonNull root["result"])["detail"] |> nonNull).AsObject()
                        missing |> Option.iter (detail.Remove >> ignore)

                        let event =
                            match ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes (root.ToJsonString()) with
                            | Ok frame -> ClientEvent.Received frame
                            | Error(ClientReadError.InvalidReply(id, reason)) -> ClientEvent.InvalidReply(id, reason)
                            | Error error -> failtest error.text

                        ClientTransition.update 0L event selected

                    let accepted, _ = receive None

                    Expect.isSome
                        (ClientState.selectedSession accepted)
                        ("a complete snapshot is accepted: " + string accepted.notice)

                    for missing in [ "root"; "context" ] do
                        let rejected, effects = receive (Some missing)

                        Expect.isNone
                            (ClientState.selectedSession rejected)
                            "invalid metadata cannot establish a snapshot"

                        Expect.isSome rejected.notice "metadata failure is visible"
                        Expect.isEmpty effects "invalid metadata cannot start history repair"

                testCase "visiting a child source routes by identity and Back returns to the originating Session"
                <| fun _ ->
                    let initial, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                            (ClientState.create (absolutePath "/project") "main")

                    let child =
                        { session with
                            session = "child"
                            selector = "child"
                            parent = Some "s"
                            root = "s"
                            head = None
                        }

                    let initial, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session child)))
                            initial

                    let origin, _ = apply (ClientAction.OpenPanel PanelKind.Status) initial

                    let visited, _ =
                        apply (ClientAction.VisitSession("child", SessionDestination.Panel PanelKind.Settings)) origin

                    Expect.equal visited.selected "child" "child is the explicit target"
                    Expect.equal visited.panel.Value.name PanelKind.Settings "destination opens on child"

                    let closed, _ = apply ClientAction.ClosePanel visited
                    Expect.equal closed.selected "main" "Back restores the original Session before panel navigation"

                testCase "cross-session Settings returns focus to the covered Status panel"
                <| fun () ->
                    for close in [ ClientAction.Escape; ClientAction.ClosePanel ] do
                        let initial = ClientState.create (absolutePath "/project") "main"

                        let initial =
                            { initial with
                                interaction =
                                    { initial.interaction with
                                        terminal =
                                            { initial.interaction.terminal with
                                                FocusedKey = "conversation-item"
                                                FocusedRegion = "conversation"
                                            }
                                    }
                            }

                        let status, _ = apply (ClientAction.OpenPanel PanelKind.Status) initial

                        let visited, _ =
                            apply
                                (ClientAction.VisitSession("child", SessionDestination.Panel PanelKind.Settings))
                                status

                        Expect.isNone
                            (FocusReturns.surface visited.interaction.focusReturns)
                            "a new Session consumes the old surface"

                        let restored, _ = apply close visited
                        Expect.equal restored.selected "main" "the covered Session is restored"
                        Expect.equal restored.panel.Value.name PanelKind.Status "Status is restored"
                        Expect.equal restored.focusOrigin status.focusOrigin "focus returns to the covered panel"
                        let closed, _ = apply close restored
                        Expect.isNone closed.panel "the restored Status closes"
                        Expect.isTrue (ClientState.composerFocused closed) "the new surface returns to composer"

                        Expect.isNone
                            (FocusReturns.surface closed.interaction.focusReturns)
                            "the surface return is consumed"

                testCase "deleting the active Session from transcript-opened Sessions focuses the fresh composer"
                <| fun () ->
                    for workspace in
                        [
                            WorkspaceSnapshot.None
                            WorkspaceSnapshot.Worktree(
                                "/removed",
                                "tree",
                                "/repo",
                                "base",
                                SnapshotWorktreeState.Sealed,
                                None,
                                SnapshotAccess.ReadWrite
                            )
                        ] do
                        let initial, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Event(HostEvent.Session { session with workspace = workspace })
                                ))
                                (ClientState.create (absolutePath "/project") "main")

                        let initial =
                            { initial with
                                connection = ConnectionState.Connected
                                interaction =
                                    { initial.interaction with
                                        terminal =
                                            { initial.interaction.terminal with
                                                FocusedKey = "conversation-item"
                                                FocusedRegion = "conversation"
                                            }
                                    }
                            }

                        let loading, effects = apply (ClientAction.OpenPanel PanelKind.Hub) initial

                        let query =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Sessions(id, _)) -> Some id
                                | _ -> None)

                        let opened, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Reply(query, HostReply.Sessions((SessionPage.create [] None)))
                                ))
                                loading

                        let confirming, _ =
                            apply (ClientAction.Detail(DetailAction.ConfirmSessionDelete session.session)) opened

                        let deleting, effects =
                            apply (ClientAction.Detail DetailAction.AcceptHubConfirmation) confirming

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.DeleteSession(id, _, _)) -> Some id
                                | _ -> None)

                        let deleted, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Deleted(session.session, 1))))
                                deleting

                        Expect.notEqual deleted.selected "main" "deletion opens a fresh draft"
                        Expect.isNone deleted.panel "Sessions closes"
                        Expect.isEmpty deleted.coveredPanels "deletion consumes the panel stack"
                        Expect.isTrue (ClientState.composerFocused deleted) "the fresh composer receives focus"

                        Expect.isNone
                            (FocusReturns.surface deleted.interaction.focusReturns)
                            "no transcript return leaks"

                        let typed, _ = apply (ClientAction.TypeComposerText "fresh draft") deleted

                        Expect.equal
                            (ClientState.composerEditor typed).Text
                            "fresh draft"
                            "typing reaches the new draft"

                        let _, effects = apply ClientAction.ComposerEnter typed

                        match (message effects).target with
                        | MessageTarget.Selector(_, setup) ->
                            Expect.equal
                                setup.workdir
                                (Some(AbsolutePath.create initial.workdir))
                                "new Session uses the startup directory"
                        | _ -> failtest "expected a new Session selector"

                testCase "panel focus intent and origin are restored by pure navigation"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    terminal =
                                        { initial.interaction.terminal with
                                            FocusedKey = "conversation-item"
                                            FocusedRegion = "conversation"
                                        }
                                }
                        }

                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Search) initial

                    Expect.equal
                        (FocusReturns.surface opened.interaction.focusReturns)
                        (Some initial.focusOrigin)
                        "origin saved"

                    Expect.equal opened.interaction.terminal.FocusedRegion "panel" "panel receives focus intent"

                    Expect.equal
                        opened.interaction.terminal.FocusedKey
                        (opened.panel.Value.ControlKey "query")
                        "Search focuses its own query instead of reusing the old control"

                    let closed, _ = apply ClientAction.ClosePanel opened

                    Expect.equal closed.interaction.terminal.FocusedKey "conversation-item" "origin key restored"
                    Expect.equal closed.interaction.terminal.FocusedRegion "conversation" "origin region restored"
                    Expect.isNone (FocusReturns.surface closed.interaction.focusReturns) "saved origin consumed"

                testCase "switching or creating a session from Sessions focuses the composer"
                <| fun () ->
                    for action, target in
                        [
                            ClientAction.SelectSession "other", "other"
                            ClientAction.NewSession "new", "new"
                        ] do
                        let initial = ClientState.create (absolutePath "/project") "main"

                        let initial =
                            { initial with
                                interaction =
                                    { initial.interaction with
                                        terminal =
                                            { initial.interaction.terminal with
                                                FocusedKey = "conversation"
                                                FocusedRegion = "conversation"
                                            }
                                    }
                            }

                        let opened, _ = apply (ClientAction.OpenPanel PanelKind.Hub) initial
                        let selected, _ = apply action opened

                        Expect.equal selected.selected target "the destination is selected"
                        Expect.isNone selected.panel "Sessions closes"
                        Expect.isTrue (ClientState.composerFocused selected) "typing reaches the destination composer"
                        Expect.isNone (FocusReturns.surface selected.interaction.focusReturns) "old focus is consumed"

                        let typed, _ = apply (ClientAction.TypeComposerText "draft") selected
                        Expect.equal (ClientState.composerEditor typed).Text "draft" "the destination accepts typing"

                testCase "utility and settings return to the originating browser and focus"
                <| fun _ ->
                    let step action state =
                        let next, _ = apply action state
                        next

                    let initial = ClientState.create (absolutePath "/project") "main"
                    let browser = step (ClientAction.OpenPanel PanelKind.Hub) initial

                    let browser =
                        { browser with
                            interaction =
                                { browser.interaction with
                                    terminal =
                                        { browser.interaction.terminal with
                                            FocusedKey = browser.panel.Value.ControlKey "hub:list"
                                            FocusedRegion = "panel"
                                        }
                                }
                        }

                    let status = step (ClientAction.OpenPanel PanelKind.Status) browser
                    use page = JsonDocument.Parse "{\"entries\":[{\"session\":\"retained-session\"}]}"

                    let response =
                        ClientEvent.Received(
                            QueryResponseFixtures.notification (
                                "sessions",
                                (PanelRouter.activeRequest browser browser.panel.Value).Value,
                                page.RootElement
                            )
                        )

                    let received, _ = (ClientTransition.update 0L) response status

                    Expect.equal
                        received.panel.Value.name
                        PanelKind.Status
                        "background browser response cannot replace the utility"

                    let restored = step ClientAction.ClosePanel received

                    Expect.isTrue
                        ((QueryResponseFixtures.panelRows restored).ContainsKey "retained-session")
                        "return reconciles the accepted background page"

                    Expect.equal (restored.panel |> Option.map _.name) (Some PanelKind.Hub) "Back restores the browser"

                    Expect.equal
                        restored.interaction.terminal.FocusedKey
                        (browser.panel.Value.ControlKey "hub:list")
                        "identity focus survives inspection"

                    let settings = step (ClientAction.OpenPanel PanelKind.Settings) browser
                    let restored = step ClientAction.ClosePanel settings

                    Expect.equal
                        (restored.panel |> Option.map _.name)
                        (Some PanelKind.Hub)
                        "Settings Back restores actual origin"

                    Expect.equal
                        restored.interaction.terminal.FocusedKey
                        (restored.panel.Value.ControlKey "hub:list")
                        "Settings restores focus"

                    let conversation = step ClientAction.JumpToLatest settings
                    Expect.isNone conversation.panel "explicit conversation destination does not restore a browser"

                    Expect.isEmpty conversation.coveredPanels "explicit destination consumes origin"

                    let settingsFromStatus = step (ClientAction.OpenPanel PanelKind.Settings) status

                    let helpPanel = step ClientAction.OpenShortcuts settingsFromStatus

                    let settingsAgain = step ClientAction.ClosePanel helpPanel

                    Expect.equal
                        (settingsAgain.panel |> Option.map _.name)
                        (Some PanelKind.Settings)
                        "closing Help returns to Settings"

                    let statusAgain = step ClientAction.ClosePanel settingsAgain

                    Expect.equal
                        (statusAgain.panel |> Option.map _.name)
                        (Some PanelKind.Status)
                        "Settings returns to its immediate origin"

                    let browserAgain = step ClientAction.ClosePanel statusAgain

                    Expect.equal
                        (browserAgain.panel |> Option.map _.name)
                        (Some PanelKind.Hub)
                        "the prior browser return path is preserved"

                    let covered =
                        settingsFromStatus
                        |> step (ClientAction.OpenPanel PanelKind.Close)
                        |> step (ClientAction.OpenPanel PanelKind.Status)

                    let received, _ = (ClientTransition.update 0L) response covered
                    let afterStatus = step ClientAction.ClosePanel received

                    Expect.equal
                        (afterStatus.panel |> Option.map _.name)
                        (Some PanelKind.Close)
                        "closing covered status returns through the panel stack"

                    let afterPrefs = step ClientAction.ClosePanel afterStatus

                    Expect.equal
                        (afterPrefs.panel |> Option.map _.name)
                        (Some PanelKind.Settings)
                        "closing Help returns to Settings"

                    let afterSettings = step ClientAction.ClosePanel afterPrefs

                    Expect.equal
                        (afterSettings.panel |> Option.map _.name)
                        (Some PanelKind.Status)
                        "closing Settings returns to Status"

                    let restored = step ClientAction.ClosePanel afterSettings

                    Expect.equal
                        (restored.panel |> Option.map _.name)
                        (Some PanelKind.Hub)
                        "the earlier return stack survives"

                    Expect.isTrue
                        ((QueryResponseFixtures.panelRows restored).ContainsKey "retained-session")
                        "deeply covered browser accepts its response once"

                    Expect.isEmpty restored.coveredPanels "all return frames were consumed"


                testCase "opening Config and fallback prefer the settings list"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Settings) initial

                    let focused = opened

                    let target key region =
                        {
                            Key = key
                            Region = region
                            Bounds = Rect.Empty
                            IsEditor = region = "composer"
                            SkipVerticalNavigation = false
                        }

                    let scope = focused.panel.Value.keyScope

                    let targets =
                        [
                            target (scope.key "scroll") "panel"
                            target (scope.key "settings:entry:settings-filter") "panel"
                            target (scope.key "settings:list:settings-fields") "panel"
                            target "main:message" "composer"
                        ]

                    Expect.equal focused.interaction.terminal.FocusedRegion "panel" "panel is the requested region"

                    Expect.equal
                        focused.interaction.terminal.FocusedKey
                        (scope.key "settings:list:settings-fields")
                        "Config opens on its list"

                    Expect.equal
                        (ClientNavigation.fallback focused "panel" targets |> Option.map _.Key)
                        (Some(scope.key "settings:list:settings-fields"))
                        "fallback prefers the list"

                testCase "Git branch refresh coalesces and rejects a stale directory result"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let pending, effects = apply ClientAction.RefreshGitBranch initial

                    let firstId =
                        effects
                        |> List.pick (function
                            | ClientEffect.ReadGitBranch("main", id, workdir) when workdir = (absolutePath "/project") ->
                                Some id
                            | _ -> None)

                    let repeated, effects = apply ClientAction.RefreshGitBranch pending
                    Expect.isEmpty effects "one read is in flight for this directory"
                    Expect.equal repeated.requestSequence pending.requestSequence "coalescing allocates no request"

                    let moved, effects =
                        apply (ClientAction.SetBinding(Some(absolutePath "/other"), None, None)) repeated

                    Expect.isNone (ClientState.gitBranch moved) "old branch is hidden immediately"
                    let refreshed, repeatedEffects = apply ClientAction.RefreshGitBranch moved
                    Expect.isEmpty repeatedEffects "binding transition already started the replacement read"

                    let secondId =
                        effects
                        |> List.pick (function
                            | ClientEffect.ReadGitBranch("main", id, workdir) when workdir = (absolutePath "/other") ->
                                Some id
                            | _ -> None)

                    Expect.isFalse (firstId = secondId) "binding change starts a distinct read"

                    let afterOld, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.GitBranchRead("main", firstId, (absolutePath "/project"), Some "old"))
                            refreshed

                    Expect.isNone (ClientState.gitBranch afterOld) "old directory result cannot apply"

                    let afterNew, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.GitBranchRead("main", secondId, (absolutePath "/other"), Some "topic"))
                            afterOld

                    Expect.equal (ClientState.gitBranch afterNew) (Some "topic") "current result is shown"

                testCase "Git branch read cannot cross a Session identity change"
                <| fun _ ->
                    let pending, effects =
                        ClientState.create (absolutePath "/project") "main"
                        |> apply ClientAction.RefreshGitBranch

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.ReadGitBranch(_, id, _) -> Some id
                            | _ -> None)

                    let bound, boundEffects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                            pending

                    let late, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.GitBranchRead("main", id, (absolutePath "/project"), Some "old"))
                            bound

                    Expect.isNone (ClientState.gitBranch late) "draft lookup cannot fill a bound Session"

                    let current, effects = apply ClientAction.RefreshGitBranch late

                    Expect.isEmpty effects "Session transition already started its lookup"

                    Expect.isTrue
                        (boundEffects
                         |> List.exists (function
                             | ClientEffect.ReadGitBranch("main", _, workdir) when workdir = (absolutePath "/project") ->
                                 true
                             | _ -> false))
                        "bound Session starts its own lookup"

                    Expect.isNone (ClientState.gitBranch current) "no branch is guessed from Session metadata"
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
            "interruption/unit"
            [
                testCase "type-ahead stays editable and interruption preserves partial output with duration"
                <| fun () ->
                    let state =
                        running ()
                        |> note (ServerFrame.Event(HostEvent.Delta("s", None, false, "partial response")))
                        |> typeText "next request"
                        |> clock 4500L

                    Expect.equal (ClientState.composerEditor state).Text "next request" "streaming never locks input"

                    let stopped =
                        state
                        |> act ClientAction.Escape
                        |> note (ServerFrame.Event(HostEvent.Session session))

                    let partial =
                        (ClientState.conversation stopped).items
                        |> Map.values
                        |> Seq.find (fun item -> item.text.Contains "partial response")

                    Expect.equal partial.state ItemState.Interrupted "partial response remains honest"
                    Expect.stringContains partial.label "✕ interrupted after 3s" "duration survives settlement"

                    let buffer, _ = render 84 24 false stopped
                    let screen = [ for y in 0..23 -> buffer.RowText y ] |> String.concat "\n"
                    Expect.stringContains screen "partial response" "partial assistant output remains visible"
                    Expect.stringContains screen "✕ interrupted after 3s" "interrupted duration renders with the reply"

                    Expect.equal
                        (ClientState.composerEditor stopped).Text
                        "next request"
                        "interruption preserves type-ahead"
            ]


module private PanelInteraction =

    open System
    open System.Collections.Generic
    open Expecto
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui
    open Galatea.TestSupport

    open Galatea.App.ClientPanelTestFixture

    let tests =
        testList
            "rewind action ownership/unit"
            [
                testCase "rewind pages automatically and keeps selection across prepends within each open's budget"
                <| fun () ->
                    let press action state =
                        act (panelMessage (PanelMsg.Rewind action) state) state |> fst

                    let selected (state: ClientSnapshot) =
                        match state.panel.Value.state with
                        | PanelPage.Rewind local -> local.selectedPrompt
                        | _ -> failtest "Expected Rewind"

                    let settle sequence cursor state effects =
                        let id, query = historyRequest effects
                        Expect.equal query.cursor (Some $"page-{sequence}") "the next older cursor is used"

                        let item =
                            HistoryResponseFixtures.user
                                "root"
                                $"p-{sequence}"
                                None
                                (int64 sequence)
                                $"Prompt {sequence}"

                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.History("root", HistoryResponseFixtures.page [ item ] [] cursor)
                                )
                            ))
                            state

                    let loading, effects =
                        { ClientState.create (absolutePath "/project") "root" with
                            connection = ConnectionState.Connected
                        }
                        |> ClientConversations.change "root" (ConversationState.bind "root")
                        |> ClientState.history false "root" None None

                    let id, _ = historyRequest effects
                    let newest = HistoryResponseFixtures.user "root" "prompt" None 100L "Newest prompt"
                    let firstPage = HistoryResponseFixtures.page [ newest ] [] (Some "page-40")

                    let start, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Reply(id, HostReply.History("root", firstPage))))
                            loading

                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Rewind) start
                    let first, effects = settle 40 (Some "page-39") opened effects

                    Expect.equal
                        (selected first)
                        (Some "prompt")
                        "the newest prompt stays highlighted after the first prepend"

                    let changed = press (RewindMsg.Select "p-40") first

                    let final, effects =
                        ((changed, effects), [ 39..-1..9 ])
                        ||> List.fold (fun (state, effects) sequence ->
                            let next, effects = settle sequence (Some $"page-{sequence - 1}") state effects
                            Expect.equal (selected next) (Some "p-40") "older prompts preserve the user's highlight"
                            next, effects)

                    Expect.isEmpty effects "one open sends only 32 older reads"
                    Expect.hasLength (ClientState.rewindPrompts final) 33 "all completed pages contributed prompts"

                    let reopened, effects =
                        final
                        |> apply ClientAction.ClosePanel
                        |> act (ClientAction.OpenPanel PanelKind.Rewind)

                    let complete, effects = settle 8 None reopened effects
                    Expect.isEmpty effects "an exhausted cursor stops the chain"
                    Expect.hasLength (ClientState.rewindPrompts complete) 34 "reopening resumes from the saved cursor"

                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Rewind) start
                    let closed = apply ClientAction.ClosePanel opened
                    let _, effects = settle 40 (Some "page-39") closed effects
                    Expect.isEmpty effects "an in-flight reply cannot extend a closed panel's chain"

                testCase "rewind preparation blocks fork and direct history actions"
                <| fun () ->
                    let preparing, effects = routeFocused "Enter" (rewind ())

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.ReadHistory(id, { view = HistoryReadView.InputDraft _ })) ->
                                Some id
                            | _ -> None)

                    Expect.isTrue (ClientState.rewindBusy preparing) "InputDraft counts as busy"
                    let screen, _ = frame 110 40 ignore preparing
                    Expect.stringContains screen "Preparing…" "the top rule shows request progress"
                    Expect.isFalse (screen.Contains "f fork") "fork hint hidden while preparing"

                    let next, effects = routeFocused "f" preparing
                    Expect.isEmpty effects "busy fork emits no request"
                    Expect.equal next.panel.Value.scope preparing.panel.Value.scope "busy key keeps rewind open"

                    for action in
                        [
                            ClientAction.ForkBeforePrompt "prompt"
                            ClientAction.ForkConversation
                            ClientAction.LoadHistory(Some "older", None)
                        ] do
                        Expect.isEmpty (act action preparing |> snd) "transition guards bypassed bindings too"

                    let rewinding, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.History(
                                        "root",
                                        HistoryReply.InputDraft
                                            {
                                                input = "prompt"
                                                text = "Original prompt"
                                            }
                                    )
                                )
                            ))
                            preparing

                    Expect.isTrue (ClientState.rewindBusy rewinding) "mutation remains busy after preparation"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Control(_, ControlRequest.Rewind _)) -> true
                             | _ -> false))
                        "delayed draft starts the intended rewind"

                    Expect.isEmpty (routeFocused "f" rewinding |> snd) "mutation also blocks fork"
            ]


let tests =
    testList "client transitions" (existingTests @ [ Presentation.tests; PanelInteraction.tests ])
