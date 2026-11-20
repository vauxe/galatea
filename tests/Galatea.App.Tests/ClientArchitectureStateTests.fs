module Galatea.App.ClientArchitectureStateTests

open System
open System.Text.Json
open Expecto
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private apply action state =
    (ClientTransition.update 120 40) (ClientEvent.Act action) state

let private withEditor key editor state =
    { state with
        interaction =
            { state.interaction with
                editors = state.interaction.editors.Add(key, editor) } }

let private message effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(Request.Message value) -> Some value
        | _ -> None)

let private session =
    { session = "s"
      selector = "main"
      title = None
      preview = ""
      parent = None
      state = SessionRunState.Idle
      goal = None
      binding =
        { model = "echo"
          reasoning_effort = None
          workdir = (absolutePath "/project")
          tools = [] }
      question = None
      budget_owner = "s"
      budget_limit = None
      balance = None
      instance = "fixture"
      revision = 0L
      history_position = 0L
      path_position = 0L
      active_calls = []
      tokens_charged = 0L
      blocked_calls = []
      running_calls = 0
      context =
        { estimated_tokens = None
          window_tokens = 1000L } }

let private historyRequest effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(Request.ReadHistory(id, { view = HistoryReadView.Conversation query })) -> Some(id, query)
        | _ -> None)

let private historyItem position : HistoryItem =
    { id = "input:" + string position
      record = Some(RecordId.create (string position))
      session = "s"
      sequence = position
      recorded_at_ms = position
      kind = ItemKind.User
      label = "Message"
      tool = None
      text = Some("message " + string position)
      state = None
      call = None
      turn = None

      source = Some "user"
      parts = []
      part_count = 0
      arguments = None
      summary = None
      metadata = None
      availability = ContentAvailability.Exact }

let private historyPage id boundary cursor positions state =
    let data =
        HostJson.serializeToElement
            {| snapshot = boundary
               entries = positions |> List.map historyItem
               cursor = cursor |}

    (ClientTransition.update 120 40) (ClientEvent.Received(HistoryResponseFixtures.notification (id, data))) state

let tests =
    testList
        "client architecture state"
        [ testList
              "unit"
              [ testCase
                    "rewind snapshots replace history and ignore an older in-flight page without changing the draft"
                <| fun () ->
                    let step event state =
                        ClientTransition.update 120 40 event state

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") (TextEditor("unsent draft"))

                    let loading, effects =
                        step
                            (ClientEvent.Received(Notification.Session { session with history_position = 10L }))
                            initial

                    let first, _ = historyRequest effects
                    let loaded, _ = historyPage first 10L None [ 5L; 10L ] loading

                    let pending, effects =
                        step
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        revision = 1L
                                        history_position = 15L }
                            ))
                            loaded

                    let stale, _ = historyRequest effects

                    let rewound, effects =
                        step
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        revision = 2L
                                        history_position = 20L
                                        path_position = 19L }
                            ))
                            pending

                    let fresh, query = historyRequest effects
                    Expect.isNone query.after "new selection reloads from a fresh boundary"
                    Expect.isEmpty (ClientState.conversation rewound).items "old selected records disappear"

                    Expect.equal
                        rewound.interaction.editors[EditorKey.Message "main"].Text
                        "unsent draft"
                        "local editor survives"

                    let ignored, _ = historyPage stale 15L None [ 15L ] rewound

                    Expect.isFalse
                        ((ClientState.conversation ignored).items.ContainsKey "input:15")
                        "stale page cannot restore the suffix"

                    let restored, _ = historyPage fresh 20L None [ 5L ] ignored

                    Expect.isTrue
                        ((ClientState.conversation restored).items.ContainsKey "input:5")
                        "selected prefix is loaded"

                    Expect.isFalse
                        ((ClientState.conversation restored).items.ContainsKey "input:10")
                        "removed suffix stays absent"
                testCase "double Escape previews history and editing cancels the prime"
                <| fun () ->
                    let initial, _ =
                        ClientTransition.update
                            120
                            40
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create (absolutePath "/project") "main")

                    let initial = { initial with connected = true }
                    let primed, effects = apply ClientAction.BacktrackEscape initial
                    Expect.isTrue primed.interaction.backtrackPrimed "first press primes"
                    Expect.isNone primed.panel "first press does not open a view"
                    Expect.isEmpty effects "preview has no destructive effect"
                    let browsing, effects = apply ClientAction.BacktrackEscape primed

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

                    let fresh, _ = apply ClientAction.BacktrackEscape empty
                    Expect.isNone fresh.panel "typing resets the pair"

                    let busy =
                        { initial with
                            sessions = initial.sessions.Add(session.session, { session with running_calls = 1 }) }

                    Expect.isFalse (ClientState.canBacktrack busy) "execution owns cancellation"
                    Expect.isFalse (ClientState.canBacktrack typed) "draft is not overwritten"
                testCase "rewind preparation restores complete input only after acceptance and keeps newer drafts"
                <| fun () ->
                    let step event state =
                        ClientTransition.update 120 40 event state

                    let initial, _ =
                        step
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create (absolutePath "/project") "main")

                    let initial = { initial with connected = true }
                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Rewind) initial
                    let preparing, effects = apply (ClientAction.RewindPrompt "turn-input") opened

                    let read =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.ReadHistory(id, { view = HistoryReadView.InputDraft _ })) ->
                                Some id
                            | _ -> None)

                    let draft =
                        { input = "turn-input"
                          text = String.replicate 8000 "原文"
                          references = [] }

                    let rewinding, effects =
                        step (ClientEvent.Received(Notification.History(read, HistoryReply.InputDraft draft))) preparing

                    let control =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Control(id, ControlRequest.Rewind(_, "turn-input"))) -> Some id
                            | _ -> None)

                    Expect.equal
                        (ClientComposer.editor rewinding).Text
                        ""
                        "loading and submitting do not overwrite input"

                    let typed, _ =
                        apply (ClientAction.SetEditor(EditorKey.Message "main", TextEditor("new draft"))) rewinding

                    let accepted, _ =
                        step (ClientEvent.Received(Notification.Accepted(control, "s", "control-record", 20L))) typed

                    Expect.equal
                        (ClientComposer.editor accepted).Text
                        (draft.text + "\n\nnew draft")
                        "exact original and newer draft survive"

                    Expect.isNone accepted.panel "successful edit returns to composer"

                    Expect.equal
                        (ClientNavigation.origin accepted).region
                        FocusRegion.Composer
                        "composer receives focus"

                    let closed, _ = apply ClientAction.ClosePanel preparing
                    let reopened, _ = apply (ClientAction.OpenPanel PanelKind.Rewind) closed

                    let ignored, effects =
                        step (ClientEvent.Received(Notification.History(read, HistoryReply.InputDraft draft))) reopened

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Control _) -> true
                             | _ -> false))
                        "cancelled preparation cannot rewind after reopening"

                    Expect.equal (ClientComposer.editor ignored).Text "" "cancelled input is not restored"

                    for navigation in
                        [ ClientAction.OpenPanel PanelKind.Settings
                          ClientAction.OpenWorkspace
                          ClientAction.ShowConversation
                          ClientAction.NewSession "other" ] do
                        let left, _ = apply navigation preparing
                        let returned, _ = apply ClientAction.ClosePanel left

                        let _, effects =
                            step
                                (ClientEvent.Received(Notification.History(read, HistoryReply.InputDraft draft)))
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
                        step (ClientEvent.Received(Notification.History(read, HistoryReply.InputDraft draft))) changed

                    Expect.isEmpty effects "editing during preparation cancels mutation"
                    Expect.equal (ClientComposer.editor unchanged).Text "keep" "newer draft stays exact"
                testCase "rewind confirmation retains exact recovery across disconnect"
                <| fun () ->
                    let step event state =
                        ClientTransition.update 120 40 event state

                    let initial, _ =
                        step
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create (absolutePath "/project") "main")

                    let opened, _ =
                        apply (ClientAction.OpenPanel PanelKind.Rewind) { initial with connected = true }

                    let preparing, effects = apply (ClientAction.RewindPrompt "turn-input") opened

                    let read =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.ReadHistory(id, { view = HistoryReadView.InputDraft _ })) ->
                                Some id
                            | _ -> None)

                    let reference =
                        WorkspaceResponseFixtures.captured "original-file" "original.txt" "saved"

                    let draft =
                        { input = "turn-input"
                          text = "original prompt"
                          references = [ reference ] }

                    let rewinding, effects =
                        step (ClientEvent.Received(Notification.History(read, HistoryReply.InputDraft draft))) preparing

                    let request =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Control(_, ControlRequest.Rewind _) as request) -> Some request
                            | _ -> None)

                    let id = Request.id request
                    let disconnected, _ = step (ClientEvent.Disconnected "receipt lost") rewinding

                    Expect.equal
                        disconnected.pending[id].context
                        (RequestContext.RestorePrompt draft)
                        "original is retained"

                    let _, effects = apply (ClientAction.RewindPrompt draft.input) disconnected
                    Expect.isEmpty effects "disconnected retry sends nothing"
                    let connected, effects = step ClientEvent.Reconnected disconnected

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Control _) -> true
                             | _ -> false))
                        "reconnect does not replay mutation"

                    let refreshed, _ =
                        step
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        revision = 1L
                                        path_position = 19L
                                        history_position = 20L }
                            ))
                            connected

                    let typed, _ =
                        apply (ClientAction.SetEditor(EditorKey.Message "main", TextEditor("new draft"))) refreshed

                    let superseded, _ = apply (ClientAction.SendControl(ControlRequest.Pause "s")) typed
                    let closed, _ = apply ClientAction.ClosePanel superseded
                    let reopened, _ = apply (ClientAction.OpenPanel PanelKind.Rewind) closed

                    Expect.isEmpty
                        (ClientState.rewindCandidates reopened)
                        "refreshed history can omit the original prompt"

                    Expect.equal
                        (ClientState.pendingRewind reopened |> Option.map snd)
                        (Some draft)
                        "the pending prompt remains available"

                    let _, effects = apply (ClientAction.RewindPrompt "different-input") reopened
                    Expect.isEmpty effects "another turn cannot replace an unconfirmed edit"
                    let retrying, effects = apply (ClientAction.RewindPrompt draft.input) reopened

                    Expect.equal
                        effects
                        [ ClientEffect.Send request ]
                        "retry preserves identity and payload despite intervening operations"

                    let confirmedHere, _ =
                        step (ClientEvent.Received(Notification.Accepted(id, "s", "control-record", 19L))) retrying

                    Expect.isNone confirmedHere.panel "confirmation closes the reopened picker"

                    let switched, _ = apply (ClientAction.NewSession "other") retrying

                    let accepted, _ =
                        step (ClientEvent.Received(Notification.Accepted(id, "s", "control-record", 19L))) switched

                    Expect.equal accepted.selected "other" "late receipt does not steal focus"

                    Expect.equal
                        accepted.interaction.editors[EditorKey.Message "main"].Text
                        "original prompt\n\nnew draft"
                        "original and newer draft survive"

                    Expect.equal accepted.conversations["main"].references [ reference ] "saved attachment survives"

                    let duplicate, _ =
                        step (ClientEvent.Received(Notification.Accepted(id, "s", "control-record", 19L))) accepted

                    Expect.equal
                        duplicate.interaction.editors[EditorKey.Message "main"].Text
                        "original prompt\n\nnew draft"
                        "duplicate receipt does not duplicate text"

                    Expect.equal
                        duplicate.conversations["main"].references
                        [ reference ]
                        "duplicate receipt does not duplicate attachment"
                testCase "fork command retains the source until the backend accepts the new Session"
                <| fun () ->
                    let initial, _ =
                        ClientTransition.update
                            120
                            40
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create (absolutePath "/project") "main")

                    let initial = { initial with connected = true }

                    let literalSlash, literalEffects =
                        initial
                        |> withEditor (EditorKey.Message "main") (TextEditor("/etc/hosts"))
                        |> apply ClientAction.SubmitComposer

                    Expect.equal
                        (message literalEffects).text
                        "/etc/hosts"
                        "leading slash in composer sends literal message"

                    Expect.isNone literalSlash.notice "leading slash triggers no command error"

                    let pending, effects = apply ClientAction.ForkConversation initial

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Control(id, ControlRequest.Fork("s", _, None))) -> Some id
                            | _ -> None)

                    Expect.equal pending.selected "main" "source remains selected while pending"

                    let accepted, _ =
                        ClientTransition.update
                            120
                            40
                            (ClientEvent.Received(Notification.Accepted(id, "forked", "control-record", 20L)))
                            pending

                    Expect.equal accepted.selected "forked" "accepted fork becomes selected"
                    Expect.isTrue (accepted.conversations.ContainsKey "main") "source conversation survives"

                    let step event state =
                        ClientTransition.update 120 40 event state

                    let disconnected, _ = step (ClientEvent.Disconnected "fork receipt lost") pending

                    Expect.equal
                        disconnected.pending[id].request
                        pending.pending[id].request
                        "fork identity survives disconnection"

                    let connected, _ = step ClientEvent.Reconnected disconnected

                    for action in
                        [ ClientAction.ForkConversation
                          ClientAction.SendControl(ControlRequest.Fork("s", "another-fork", None)) ] do
                        let _, effects = apply action connected

                        Expect.equal
                            effects
                            [ ClientEffect.Send pending.pending[id].request ]
                            "repeating the original action confirms the same fork"

                    let _, effects =
                        apply
                            (ClientAction.SendControl(ControlRequest.Fork("s", "different-fork", Some "turn-input")))
                            connected

                    Expect.isEmpty effects "choosing another turn cannot replace an unconfirmed fork"

                    let superseded, _ =
                        apply (ClientAction.SendControl(ControlRequest.Pause "s")) connected

                    let retrying, effects = apply ClientAction.ForkConversation superseded

                    Expect.contains
                        effects
                        (ClientEffect.Send pending.pending[id].request)
                        "explicit retry reuses the complete original fork"

                    let confirmed, _ =
                        step (ClientEvent.Received(Notification.Accepted(id, "forked", "control-record", 20L))) retrying

                    Expect.equal confirmed.selected "forked" "explicit retry can confirm and open the original branch"
                testCase "Session workdir snapshots invalidate covered workspace requests"
                <| fun () ->
                    let step event state =
                        ClientTransition.update 100 30 event state |> fst

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> step (ClientEvent.Received(Notification.Session session))

                    let opened =
                        initial |> step (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Changes))

                    let id = opened.panel.Value.request.Value

                    let covered =
                        opened |> step (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status))

                    let changed =
                        { session with
                            revision = 1L
                            binding =
                                { session.binding with
                                    workdir = (absolutePath "/other") } }

                    let moved = covered |> step (ClientEvent.Received(Notification.Session changed))
                    Expect.isFalse (moved.pending.ContainsKey id) "snapshot retires old binding requests"

                    let late =
                        moved
                        |> step (
                            ClientEvent.Received(WorkspaceResponseFixtures.forRequest (id) None (JsonFixture.empty))
                        )

                    let restored = late |> step (ClientEvent.Act ClientAction.ClosePanel)

                    Expect.isEmpty restored.panel.Value.gitStatusEntries "late result cannot repopulate workspace cache"

                    Expect.isNone restored.panel.Value.request "covered request is cleared"
                    Expect.isNone restored.panel.Value.data "Back cannot restore old binding data"

                testCase "reference entry and dismissal are complete client transitions"
                <| fun () ->
                    let step action state =
                        ClientTransition.update 100 30 (ClientEvent.Act action) state |> fst

                    let initial = ClientState.create (absolutePath "/project") "main"
                    let opened = initial |> step (ClientAction.InsertComposerText "@")

                    Expect.equal
                        (opened.panel |> Option.map _.name)
                        (Some PanelKind.Reference)
                        "typing a marker opens the picker"

                    Expect.equal
                        opened.interaction.referenceOrigin
                        (Some("main", 0))
                        "the transition owns the insertion origin"

                    Expect.equal
                        opened.interaction.editors[(EditorKey.Message "main")].Text
                        "@"
                        "the marker is inserted once"

                    let closed = opened |> step ClientAction.ClosePanel
                    Expect.isNone closed.interaction.referenceOrigin "every close path clears the origin"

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

                testCase "search reveal and return preserve the originating panel and draft without host callbacks"
                <| fun () ->
                    let step action state =
                        ClientTransition.update 100 30 (ClientEvent.Act action) state |> fst

                    let initial, _ =
                        ClientTransition.update
                            100
                            30
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create (absolutePath "/project") "main")

                    let opened =
                        initial
                        |> step (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("unsent")))
                        |> step (ClientAction.OpenPanel PanelKind.Sessions)

                    let revealed =
                        opened
                        |> step (ClientAction.RevealSearchResult(HistoryTarget.recordOnly (RecordId.create "record")))

                    Expect.isNone revealed.panel "revealing closes the panel"
                    Expect.isSome revealed.interaction.searchReturn "return state is captured atomically"
                    let returned = revealed |> step ClientAction.ReturnToSearch

                    Expect.equal
                        (returned.panel |> Option.map _.name)
                        (Some PanelKind.Sessions)
                        "return restores the source panel"

                    Expect.isNone returned.interaction.searchReturn "return state is consumed"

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
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        state = SessionRunState.Ended }
                            ))
                            state

                    let state, _ =
                        apply (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("keep this draft"))) state

                    for action in
                        [ ClientAction.SubmitComposer
                          ClientAction.SendMessage("direct", "keep this draft") ] do
                        let rejected, effects = apply action state
                        Expect.isEmpty effects "ended Sessions never send a message"

                        Expect.equal
                            rejected.interaction.editors[(EditorKey.Message "main")].Text
                            "keep this draft"
                            "refusal preserves the draft"

                        Expect.isSome (CommandAvailability.messageReason rejected) "the hint shares the admission rule"

                testCase "Session queries and events share version ordering across reconnect"
                <| fun _ ->
                    let receive snapshot state =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session snapshot)) state
                        |> fst

                    let old =
                        { session with
                            revision = 7L
                            state = SessionRunState.Running }

                    let initial = ClientState.create (absolutePath "/project") "main" |> receive old

                    let offline, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") initial

                    let reconnect, requests =
                        (ClientTransition.update 120 40) ClientEvent.Reconnected offline

                    let id =
                        requests
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(id, query)) when query.session_id = Some "s" ->
                                Expect.isTrue query.include_ended "reconnect includes Sessions ended during the gap"
                                Some id
                            | _ -> None)

                    let ended =
                        { old with
                            revision = 9L
                            state = SessionRunState.Ended }

                    let answer = HostJson.serializeToElement {| entries = [| ended |] |}

                    let refreshed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(QueryResponseFixtures.notification ("sessions", id, answer)))
                            reconnect

                    let afterOldEvent = receive old refreshed

                    Expect.equal
                        afterOldEvent.sessions["s"].state
                        SessionRunState.Ended
                        "late live state cannot overwrite a newer query"

                    let stillOld, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "restart") afterOldEvent

                    let replacement, _ =
                        (ClientTransition.update 120 40) ClientEvent.Reconnected stillOld

                    let restarted =
                        { old with
                            instance = "replacement"
                            revision = 1L
                            state = SessionRunState.Idle }

                    let current = receive restarted replacement |> receive ended

                    Expect.equal
                        current.sessions["s"].instance
                        "replacement"
                        "old instance cannot overwrite new connection state"

                    Expect.equal
                        current.sessions["s"].state
                        SessionRunState.Idle
                        "revision restarts within a new instance"

                testCase "a newer metadata response survives an older intervening live snapshot"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let seeded, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let offline, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "gap") seeded

                    let reconnect, requests =
                        (ClientTransition.update 120 40) ClientEvent.Reconnected offline

                    let id =
                        requests
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(id, _)) -> Some id
                            | _ -> None)

                    let live =
                        { session with
                            revision = 2L
                            state = SessionRunState.Running }

                    let withLive, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session live)) reconnect

                    let newest =
                        { live with
                            revision = 3L
                            state = SessionRunState.Ended }

                    let response = HostJson.serializeToElement {| entries = [| newest |] |}

                    let updated, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(QueryResponseFixtures.notification ("sessions", id, response)))
                            withLive

                    Expect.equal
                        updated.sessions["s"].state
                        SessionRunState.Ended
                        "a live event does not cancel a fresher query"

                testCase "disconnect labels provisional output as incomplete and committed text replaces it"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let seeded, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let streamed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Delta("s", "turn", false, "before")))
                            seeded

                    let offline, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") streamed

                    let partial = offline.conversations["main"].items["stream:turn"]
                    Expect.equal partial.availability (Some ContentAvailability.Partial) "loss is explicit"
                    Expect.stringContains partial.label "incomplete" "the visible label identifies the gap"
                    let online, _ = (ClientTransition.update 120 40) ClientEvent.Reconnected offline

                    let late, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Delta("s", "turn", false, "after")))
                            online

                    Expect.equal
                        late.conversations["main"].items[partial.id].text
                        "before"
                        "disjoint fragments are not joined"

                    let complete, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Reply("s", "reply", 10L, "before missing after", Some "turn")
                            ))
                            late

                    Expect.equal
                        complete.conversations["main"].items[partial.id].text
                        "before missing after"
                        "retained reply repairs the gap"

                    Expect.equal
                        complete.conversations["main"].items[partial.id].label
                        "Agent"
                        "incomplete warning clears with confirmation"

                testCase "typed Session filters round-trip with explicit wire defaults"
                <| fun _ ->
                    let decode raw =
                        match Protocol.decode 4096 raw with
                        | Ok(Request.Sessions(_, query)) -> query
                        | result -> failtestf "Expected typed Sessions query: %A" result

                    Expect.equal
                        (decode """{"kind":"sessions","id":"defaults"}""")
                        SessionsQuery.empty
                        "omitted filters use documented defaults"

                    for name in [ "query"; "directory"; "state"; "session_id"; "cursor" ] do
                        Expect.equal
                            (Protocol.decode 4096 ("{\"kind\":\"sessions\",\"id\":\"nulls\",\"" + name + "\":null}"))
                            (Error
                                { id = Some "nulls"
                                  session = None
                                  text = "$." + name + " cannot be null" })
                            "requests omit absent optional text instead of sending null"

                    let filters =
                        { SessionsQuery.empty with
                            session_id = Some "session"
                            query = Some "hello"
                            directory = Some(absolutePath "/project")
                            state = Some SessionRunState.Idle
                            include_ended = true
                            attention_only = true
                            cursor = Some "next-page"
                            page_size = Some 17 }

                    let encoded = ClientProtocol.encode (Request.Sessions("filters", filters))
                    Expect.equal (decode encoded) filters "every stable filter survives both codecs"

                    Expect.equal
                        (decode
                            """{"kind":"sessions","id":"false","include_ended":false,"attention_only":false,"query":""}""")
                        { SessionsQuery.empty with
                            query = Some "" }
                        "false flags and an explicit empty search remain valid"

                    for fields in
                        [ "\"query\":7"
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
                          "\"unknown\":true" ] do
                        Expect.isError
                            (Protocol.decode 4096 ("{\"kind\":\"sessions\",\"id\":\"invalid\"," + fields + "}"))
                            "malformed stable fields fail at the protocol boundary"

                testCase "shared history repair fills every page and coalesces newer snapshots without changing drafts"
                <| fun () ->
                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") (TextEditor("unsent draft"))

                    let first, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session { session with history_position = 10L }))
                            initial

                    let id, query = historyRequest effects
                    Expect.equal query.through (Some 10L) "first read uses its Session cutoff"
                    let loaded, _ = historyPage id 10L (Some "older") [ 10L ] first
                    Expect.equal (ClientState.conversation loaded).historyThrough (Some 10L) "initial window accepted"

                    let repairing, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        revision = 1L
                                        history_position = 50L }
                            ))
                            loaded

                    let id, query = historyRequest effects

                    Expect.equal
                        (query.after, query.through)
                        (Some 10L, Some 50L)
                        "repair reads only the missing interval"

                    let newer, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        revision = 2L
                                        history_position = 55L }
                            ))
                            repairing

                    Expect.isEmpty effects "newer snapshot does not create a concurrent history read"

                    let live, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Reply("s", "live", 1L, "live result", Some "turn")))
                            newer

                    let partial, effects =
                        historyPage id 50L (Some "gap-page") (List.rev [ 19L .. 50L ]) live

                    Expect.equal
                        (ClientState.conversation partial).historyThrough
                        (Some 10L)
                        "partial repair cannot claim coverage"

                    Expect.stringContains
                        (ClientChrome.details partial)
                        "History: syncing to the received Session snapshot."
                        "partial history remains visibly incomplete"

                    let id, query = historyRequest effects

                    Expect.equal
                        (query.after, query.through, query.cursor)
                        (Some 10L, Some 50L, Some "gap-page")
                        "continuation keeps its original interval"

                    let repaired, effects = historyPage id 50L None (List.rev [ 11L .. 18L ]) partial

                    Expect.equal
                        (ClientState.conversation repaired).historyThrough
                        (Some 50L)
                        "all gap pages are accepted"

                    for position in 10L .. 50L do
                        Expect.isTrue
                            ((ClientState.conversation repaired).items.ContainsKey("input:" + string position))
                            "no missing history item"

                    Expect.equal
                        (ClientState.conversation repaired).cursor
                        (Some "older")
                        "repair does not replace the older-history cursor"

                    Expect.equal
                        (ClientState.conversation repaired).items["stream:turn"].text
                        "live result"
                        "live result survives backfill"

                    Expect.equal
                        repaired.interaction.editors[(EditorKey.Message "main")].Text
                        "unsent draft"
                        "shared history does not edit local input"

                    let id, query = historyRequest effects

                    Expect.equal
                        (query.after, query.through)
                        (Some 50L, Some 55L)
                        "coalesced update begins after completed repair"

                    let current, effects = historyPage id 55L None (List.rev [ 51L .. 55L ]) repaired
                    Expect.equal (ClientState.conversation current).historyThrough (Some 55L) "latest snapshot reached"
                    Expect.isEmpty effects "caught-up view stops querying"

                    Expect.isFalse
                        ((ClientChrome.details current).Contains("History:"))
                        "caught-up view clears its sync indicator"
                testCase "Session snapshots restore active tools and reject stale notifications after completion"
                <| fun () ->
                    let active: CallSnapshot =
                        { session = "s"
                          call = "tool"
                          target = (CallTargetView.Tool "read_file")
                          state = CallRunState.Running
                          sequence = 5L

                          arguments = Some "{}"
                          result = None
                          approval = None
                          summary = None
                          problem = None }

                    let running =
                        { session with
                            history_position = 5L
                            active_calls = [ active ]
                            running_calls = 1 }

                    let restored, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session running))
                            (ClientState.create (absolutePath "/project") "main")

                    Expect.equal restored.calls["tool"] active "reconnect restores current tool details"
                    let firstId, _ = historyRequest effects

                    let finished =
                        { running with
                            revision = 2L
                            history_position = 9L
                            active_calls = []
                            running_calls = 0 }

                    let ended, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session finished)) restored

                    Expect.isFalse (ended.calls.ContainsKey "tool") "fresh snapshot removes stale running state"

                    let late, effects =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Call active)) ended

                    Expect.isFalse
                        (late.calls.ContainsKey "tool")
                        "late pre-snapshot notification cannot resurrect execution"

                    Expect.isEmpty effects "stale event cannot trigger a query"
                    let caughtUp, effects = historyPage firstId 5L None [] late
                    let id, query = historyRequest effects

                    Expect.equal
                        (query.after, query.through)
                        (Some 5L, Some 9L)
                        "completion is recovered from retained history"

                    let completed =
                        { historyItem 9L with
                            id = "call:tool"
                            kind = ItemKind.Tool
                            call = Some "tool"
                            state = Some ItemState.Settled
                            text = Some "saved result" }

                    let data =
                        HostJson.serializeToElement
                            {| snapshot = 9L
                               cursor = (None: string option)
                               entries = [ completed ] |}

                    let settled, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (id, data)))
                            caughtUp

                    Expect.equal
                        (ClientState.conversation settled).items["call:tool"].text
                        "saved result"
                        "retained result replaces stale tool display"

                testCase "history repair rejects a response from the wrong snapshot"
                <| fun () ->
                    let initial, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session { session with history_position = 10L }))
                            (ClientState.create (absolutePath "/project") "main")

                    let id, _ = historyRequest effects
                    let rejected, effects = historyPage id 11L None [ 11L ] initial

                    Expect.isNone
                        (ClientState.conversation rejected).historyThrough
                        "mismatched reply cannot advance coverage"

                    Expect.isEmpty (ClientState.conversation rejected).items "mismatched content is not accepted"
                    Expect.isSome rejected.notice "failure is visible"

                    Expect.stringContains
                        (ClientChrome.details rejected)
                        "History: incomplete; reload history to retry."
                        "failure leaves a visible history gap"

                    Expect.isEmpty effects "a bad response does not create a retry loop"
                testCase "Session codec requires a valid history boundary"
                <| fun () ->
                    let encoded =
                        Protocol.encode (Notification.Session { session with history_position = 42L })

                    Expect.equal
                        (ClientProtocol.decode 4096 encoded)
                        (Ok(Notification.Session { session with history_position = 42L }))
                        "boundary crosses the wire"

                    for field in
                        [ ""
                          "\"history_position\":-1,"
                          "\"history_position\":1.5,"
                          "\"history_position\":null," ] do
                        let node =
                            System.Text.Json.Nodes.JsonNode.Parse encoded |> Option.ofObj |> Option.get

                        node.AsObject().Remove "history_position" |> ignore
                        let raw = node.ToJsonString()
                        let malformed = "{" + field + raw.Substring 1

                        Expect.isError
                            (ClientProtocol.decode 4096 malformed)
                            "missing or invalid cutoff cannot become zero"

                testCase "retained History DTOs preserve options parts and typed metadata"
                <| fun _ ->
                    let metadata =
                        { ItemMetadata.empty with
                            starts_turn = Some true
                            included_inputs = Some [ "i1" ] }

                    let source: HistoryItem =
                        { id = "input:i"
                          record = Some(RecordId.create "i")
                          session = "s"
                          sequence = 7L
                          recorded_at_ms = 1000L
                          kind = ItemKind.User
                          label = "Message"
                          tool = None
                          text = Some "hello"
                          state = None
                          call = Some "call"
                          turn = None

                          source = Some "user"
                          parts =
                            [ { kind = ContentPartKind.Text
                                text = Some "hello"
                                digest = None
                                media_type = None
                                byte_length = None
                                preview = None }
                              { kind = ContentPartKind.Reference
                                text = None
                                digest = Some "digest"
                                media_type = Some "text/plain"
                                byte_length = Some 9L
                                preview = Some "preview" } ]
                          part_count = 2
                          arguments = None
                          summary = None
                          metadata = Some metadata
                          availability = ContentAvailability.Exact }

                    let decoded =
                        use wire = JsonDocument.Parse(JsonSerializer.Serialize(source, HostJson.options))
                        (HistoryItem.decode wire.RootElement |> Result.defaultWith failwith)

                    Expect.equal decoded.id source.id "identity survives"
                    Expect.equal decoded.text (Some "hello") "Some text survives"
                    Expect.isNone decoded.state "None state survives"
                    Expect.equal decoded.parts source.parts "part options and order survive"
                    Expect.equal decoded.metadata (Some metadata) "typed metadata survives"

                    use compact =
                        JsonDocument.Parse(HistoryResponseFixtures.itemText "minimal" ",\"text\":\"preview\"")

                    let minimal =
                        (HistoryItem.decode compact.RootElement |> Result.defaultWith failwith)

                    Expect.equal minimal.parts [] "an empty list is written explicitly"
                    Expect.isNone minimal.record "omitted provenance stays unavailable"
                    Expect.isNone minimal.tool "omitted members are None"
                    Expect.equal minimal.part_count 0 "the count is written explicitly"

                    use explicitCount =
                        JsonDocument.Parse
                            """{"id":"parts","session":"s","sequence":0,"recorded_at_ms":0,"kind":"assistant","label":"","parts":[{"kind":"text","text":"hello"}],"part_count":0,"availability":"exact"}"""

                    Expect.equal
                        ((HistoryItem.decode explicitCount.RootElement |> Result.defaultWith failwith)).part_count
                        0
                        "an explicit count remains authoritative"

                    use absent = JsonDocument.Parse "null"

                    Expect.equal
                        (HistoryItem.decode absent.RootElement)
                        (Error "$ must be an object")
                        "a missing item fails as a wire problem"

                testCase "the complete transition owns navigation shell history and Git refresh decisions"
                <| fun _ ->
                    let editor = TextEditor "draft"

                    let created =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let initial =
                        { created with
                            machineName = "test-host"
                            interaction =
                                { created.interaction with
                                    shellHistory = Map.ofList [ "main", [ "ls"; "pwd" ] ]
                                    terminal =
                                        { created.interaction.terminal with
                                            FocusedKey = "main:message"
                                            FocusedRegion = "composer" } } }

                    let transition event state =
                        ClientTransition.update 80 24 event state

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

                    let running, effects =
                        transition (ClientEvent.Act(ClientAction.RunShell("shell", "pwd"))) returned

                    Expect.equal
                        running.interaction.shellHistory["main"]
                        [ "pwd"; "ls" ]
                        "history commits before execution"

                    Expect.equal initial.interaction.shellHistory["main"] [ "ls"; "pwd" ] "input snapshot is immutable"

                    Expect.exists
                        effects
                        (function
                        | ClientEffect.RunShell _ -> true
                        | _ -> false)
                        "execution remains an effect"

                    let shellItem = (ClientState.conversation running).items["shell:shell"]

                    Expect.equal
                        shellItem.metadata.Value.shell.Value.host
                        (Some "test-host")
                        "metadata uses the snapshot environment"

                    let refused, effects =
                        transition (ClientEvent.Act(ClientAction.RunShell("another", "echo"))) running

                    Expect.isEmpty effects "a refused command has no execution"

                    Expect.equal
                        refused.interaction.shellHistory["main"]
                        [ "pwd"; "ls" ]
                        "refusal does not enter history"

                    let bound, effects =
                        transition (ClientEvent.Received(Notification.Session session)) initial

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
                        transition (ClientEvent.Received(Notification.Session session)) bound

                    Expect.isEmpty sameEffects "unchanged target does not repeat refresh"

                    let _, backgroundEffects =
                        transition
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        session = "background"
                                        selector = "background" }
                            ))
                            bound

                    Expect.isEmpty backgroundEffects "background binding does not refresh the selected directory"

                testCase "direct Session controls preserve drafts across modes connection loss and late receipts"
                <| fun () ->
                    let step event state =
                        ClientTransition.update 120 40 event state

                    for action, operation in
                        [ ClientAction.PauseAgent, ControlRequest.Pause "s"
                          ClientAction.ResumeAgent, ControlRequest.Resume "s"
                          ClientAction.StopAgent, ControlRequest.Cancel "s"
                          ClientAction.CompactContext, ControlRequest.Compact "s" ] do
                        for shellMode in [ false; true ] do
                            for connected in [ false; true ] do
                                let initial, _ =
                                    step
                                        (ClientEvent.Received(Notification.Session session))
                                        (ClientState.create (absolutePath "/project") "main")

                                let initial, _ = apply (ClientAction.SetShellMode shellMode) initial
                                let key = EditorKey.composer "main" shellMode
                                let reference = WorkspaceResponseFixtures.captured "kept" "notes.txt" "source"
                                let view = initial.conversations["main"]

                                let initial =
                                    { initial with
                                        connected = connected
                                        conversations =
                                            initial.conversations.Add(
                                                "main",
                                                { view with
                                                    references = [ reference ]
                                                    shellRunning = if shellMode then Some "local-shell" else None }
                                            ) }
                                    |> withEditor key (TextEditor("unsent text"))

                                let next, effects = apply action initial
                                Expect.isNone next.panel "a control does not create a confirmation page"

                                Expect.equal
                                    next.interaction.editors[key].Text
                                    "unsent text"
                                    "control preserves the draft"

                                Expect.equal
                                    next.conversations["main"].references
                                    [ reference ]
                                    "control preserves attachments"

                                if shellMode then
                                    Expect.equal
                                        next.conversations["main"].shellRunning
                                        (Some "local-shell")
                                        "agent controls leave the local command running"

                                    let _, interrupted = apply ClientAction.Interrupt initial

                                    Expect.equal
                                        interrupted
                                        [ ClientEffect.InterruptShell "local-shell" ]
                                        "mode-aware interruption targets the local command even while disconnected"

                                if connected then
                                    let request =
                                        effects
                                        |> List.pick (function
                                            | ClientEffect.Send request -> Some request
                                            | _ -> None)

                                    match request with
                                    | Request.Control(_, actual) ->
                                        Expect.equal
                                            actual
                                            operation
                                            "explicit agent controls never interrupt a local shell"
                                    | _ -> failtest "expected a Session control"

                                    let switched, _ = apply (ClientAction.NewSession "other") next

                                    let completed, _ =
                                        step
                                            (ClientEvent.Received(
                                                Notification.Accepted(Request.id request, "s", "control", 1L)
                                            ))
                                            switched

                                    Expect.equal
                                        completed.selected
                                        "other"
                                        "a late receipt does not switch conversations"

                                    Expect.equal
                                        completed.interaction.editors[key].Text
                                        "unsent text"
                                        "origin draft survives a late receipt"
                                else
                                    Expect.isEmpty effects "disconnected actions do not send"

                        let draft = ClientState.create (absolutePath "/project") "new"
                        let refused, effects = apply action { draft with connected = true }
                        Expect.isEmpty effects "controls cannot create a Session"
                        Expect.isNone refused.panel "refusal needs no empty page"
                testCase "cancellation admission follows pending requests across receipts and reconnect"
                <| fun _ ->
                    let running =
                        { session with
                            state = SessionRunState.Running
                            running_calls = 1 }

                    let initial = ClientState.create (absolutePath "/project") "main"

                    let online, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session running)) initial

                    let requested, effects = apply ClientAction.Interrupt online

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(ControlRequest(id, _)) -> Some id
                            | _ -> None)

                    Expect.isTrue (ClientState.hasPendingCancel "main" requested) "one admission is outstanding"
                    let _, repeated = apply ClientAction.Interrupt requested
                    Expect.isEmpty repeated "repeated interruption does not duplicate pending admission"

                    let accepted, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted(id, "s", "cancel-input", 1L)))
                            requested

                    Expect.isFalse (ClientState.hasPendingCancel "main" accepted) "receipt retires admission tracking"

                    let offline, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "cancel send lost") requested

                    let offlineObservation, noSend = apply ClientAction.Interrupt offline
                    Expect.isEmpty noSend "disconnected interruption sends nothing"

                    Expect.isFalse
                        (ClientState.hasPendingCancel "main" offlineObservation)
                        "a refused local send cannot latch cancellation"

                    let reconnected, _ =
                        (ClientTransition.update 120 40) ClientEvent.Reconnected offlineObservation

                    let refreshed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session running))
                            reconnected

                    let _, retry = apply ClientAction.Interrupt refreshed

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
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") initial

                    let rejected, effects =
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                []
                            ))
                            disconnected

                    Expect.isEmpty effects "local refusal sends nothing"

                    Expect.equal
                        rejected.interaction.editors[(EditorKey.Message "main")].Text
                        "message"
                        "draft is untouched"

                    Expect.isFalse (rejected.pending.ContainsKey "request") "request was not admitted locally"

                testCase "session switch does not retarget a captured submission"
                <| fun _ ->

                    let reference = WorkspaceResponseFixtures.captured "captured-file" "file.txt" ""

                    let editor = TextEditor("from main")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let main = initial.conversations["main"]

                    let initial =
                        { initial with
                            conversations = initial.conversations.Add("main", { main with references = [ reference ] }) }

                    let switched, _ = apply (ClientAction.NewSession "other") initial

                    let submitted, effects =
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                [ reference ]
                            ))
                            switched

                    let sent = message effects
                    Expect.equal (Message.selector sent) (Some "main") "original conversation owns the message"
                    Expect.equal sent.captures [ "captured-file" ] "captured references are used"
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

                    let reference = WorkspaceResponseFixtures.captured "capture" "file" ""

                    let view = initial.conversations["main"]

                    let initial =
                        { initial with
                            conversations = initial.conversations.Add("main", { view with references = [ reference ] }) }

                    let submitted, _ =
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                [ reference ]
                            ))
                            initial

                    Expect.equal
                        submitted.interaction.editors[(EditorKey.Message "main")].Text
                        ""
                        "accepted draft clears"

                    let fresh =
                        submitted.interaction.editors[(EditorKey.Message "main")].Insert "second"

                    let typing = submitted |> withEditor (EditorKey.Message "main") fresh

                    let disconnected, effects =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") typing

                    Expect.isEmpty effects "recovery is a pure state transition"

                    Expect.equal
                        disconnected.interaction.editors[(EditorKey.Message "main")].Text
                        "second"
                        "recovery does not move newer input"

                    Expect.equal
                        disconnected.conversations["main"].references
                        []
                        "submitted reference stays with its recovered request"

                    Expect.equal disconnected.recoveredDrafts["request"].text "first" "old text is separate"

                    Expect.equal
                        disconnected.recoveredDrafts["request"].references
                        [ reference ]
                        "old reference remains owned"

                testCase "accepted receipt leaves references captured after submission alone"
                <| fun _ ->
                    let oldReference = WorkspaceResponseFixtures.captured "same-token" "old" ""

                    let freshReference = WorkspaceResponseFixtures.captured "same-token" "new" ""
                    let editor = TextEditor("message")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let view = initial.conversations["main"]

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { view with
                                        references = [ oldReference ] }
                                ) }

                    let submitted, _ =
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                [ oldReference ]
                            ))
                            initial

                    Expect.isEmpty submitted.conversations["main"].references "submitted references leave the composer"

                    let view = submitted.conversations["main"]

                    let withNewReference =
                        { submitted with
                            conversations =
                                submitted.conversations.Add(
                                    "main",
                                    { view with
                                        references = [ freshReference ] }
                                ) }

                    let accepted, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted("request", "session", "input", 1L)))
                            withNewReference

                    Expect.equal
                        accepted.conversations["main"].references
                        [ freshReference ]
                        "late receipt keeps new reference"

                testCase "rejection retains submitted text and references beside later input"
                <| fun _ ->
                    let oldReference = WorkspaceResponseFixtures.captured "old-token" "old" ""

                    let newReference = WorkspaceResponseFixtures.captured "new-token" "new" ""

                    let editor = TextEditor("first")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let view = initial.conversations["main"]

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { view with
                                        references = [ oldReference ] }
                                ) }

                    let submitted, _ =
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                [ oldReference ]
                            ))
                            initial

                    let fresh =
                        submitted.interaction.editors[(EditorKey.Message "main")].Insert "second"

                    let typing = submitted |> withEditor (EditorKey.Message "main") fresh
                    let view = typing.conversations["main"]

                    let typing =
                        { typing with
                            conversations =
                                typing.conversations.Add(
                                    "main",
                                    { view with
                                        references = [ newReference ] }
                                ) }

                    let refused, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "request"
                                      session = None
                                      text = "refused" }
                            ))
                            typing

                    Expect.equal
                        refused.interaction.editors[(EditorKey.Message "main")].Text
                        "second"
                        "new input survives unchanged"

                    Expect.equal
                        refused.conversations["main"].references
                        [ newReference ]
                        "new reference stays with the newer draft"

                    Expect.equal
                        refused.recoveredDrafts["request"].references
                        [ oldReference ]
                        "old reference stays recovered"

                    Expect.equal
                        refused.recoveredDrafts["request"].admission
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
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                captured.Text,
                                captured.Version,
                                []
                            ))
                            initial

                    Expect.equal (message effects).text "first" "captured snapshot is the submitted message"

                    Expect.equal
                        submitted.interaction.editors[(EditorKey.Message "main")].Text
                        "first more"
                        "newer draft is untouched"

                    let refused, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "request"
                                      session = None
                                      text = "refused" }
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
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                []
                            ))
                            initial

                    let refused, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "request"
                                      session = None
                                      text = "refused" }
                            ))
                            submitted

                    let restored = refused.interaction.editors[(EditorKey.Message "main")]
                    Expect.equal restored.Text editor.Text "text restored"
                    Expect.equal restored.Cursor editor.Cursor "cursor restored"
                    Expect.equal restored.Selection editor.Selection "selection restored"
                    Expect.equal restored.Version editor.Version "undo history and version restored from snapshot"
                    Expect.isFalse (refused.recoveredDrafts.ContainsKey "request") "no duplicate recovery copy"

                testCase "offline retry explains the prerequisite and never sends"
                <| fun _ ->
                    let editor = TextEditor("request")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let submitted, _ =
                        apply
                            (ClientAction.SubmitDraft(
                                "id",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                []
                            ))
                            initial

                    let offline, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") submitted

                    let retrying, effects = apply (ClientAction.RetryPending "id") offline
                    Expect.isEmpty effects "offline retry does not transmit"
                    Expect.stringContains retrying.notice.Value "Reconnect" "prerequisite is explicit"

                    let reconnected, effects =
                        (ClientTransition.update 120 40) ClientEvent.Reconnected retrying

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
                                    { initial.conversations["main"] with
                                        session = Some "s" }
                                ) }

                    let first, effects = apply (ClientAction.RefreshCapabilities("", None)) initial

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
                            "{\"session_id\":\"s\",\"version\":\"v1\",\"entries\":[{\"id\":\"old\"}],\"cursor\":\"next\"}"

                    let stale, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", firstId, oldPage.RootElement)
                            ))
                            newer

                    Expect.equal stale.capabilities["main"].query "file" "new query remains active"
                    Expect.isEmpty stale.capabilities["main"].entries "old response cannot replace it"

                    use newPage =
                        JsonDocument.Parse
                            "{\"session_id\":\"s\",\"version\":\"v2\",\"entries\":[{\"id\":\"new\",\"kind\":\"tool\",\"name\":\"new\",\"description\":\"\",\"shortened\":false}],\"cursor\":\"next\",\"binding\":{\"model\":\"test\",\"workdir\":\"/project\",\"tools\":[]}}"

                    let loaded, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", newerId, newPage.RootElement)
                            ))
                            stale

                    Expect.equal loaded.capabilities["main"].entries.Length 1 "new query is loaded"

                    let pageRequest, effects =
                        apply (ClientAction.RefreshCapabilities("file", Some "next")) loaded

                    let pageId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(SettingsRequest(id, _)) -> Some id
                            | _ -> None)

                    use changed =
                        JsonDocument.Parse
                            "{\"session_id\":\"s\",\"version\":\"v3\",\"entries\":[{\"id\":\"other\",\"kind\":\"tool\",\"name\":\"other\",\"description\":\"\",\"shortened\":false}],\"binding\":{\"model\":\"test\",\"workdir\":\"/project\",\"tools\":[]}}"

                    let rejected, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", pageId, changed.RootElement)
                            ))
                            pageRequest

                    Expect.equal
                        rejected.capabilities["main"].status
                        CapabilityStatus.Failed
                        "changed snapshot cannot mix pages"

                    Expect.equal rejected.capabilities["main"].entries.Length 1 "first page remains inspectable"

                testCase "invalid capability pages preserve accepted entries and own their failure"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let entry: CapabilityEntry =
                        { id = "known"
                          kind = CapabilityKind.Tool
                          name = "known"
                          description = "accepted"
                          source = None
                          contract_key = None
                          selected = Some true
                          available = Some true
                          activation = None
                          reason = None
                          shortened = false }

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        session = Some "s" }
                                )
                            capabilities =
                                Map.ofList
                                    [ "main",
                                      { query = ""
                                        entries = [ entry ]
                                        cursor = Some "next"
                                        version = "v1"
                                        sessionId = "s"
                                        status = CapabilityStatus.Ready
                                        notice = None } ] }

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
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", requestId, malformed.RootElement)
                            ))
                            pending

                    Expect.equal
                        failed.capabilities["main"].entries
                        [ entry ]
                        "malformed data preserves accepted entries"

                    Expect.equal
                        failed.capabilities["main"].status
                        CapabilityStatus.Failed
                        "malformed data is not an empty success"

                    Expect.isSome failed.capabilities["main"].notice "the response failure is visible"
                    Expect.isFalse (failed.pending.ContainsKey requestId) "invalid responses retire their requests"

                testCase "goal edit sends a complete definition and requires explicit review of a newer revision"
                <| fun _ ->
                    let goal =
                        { revision = 2L
                          state = GoalRunState.Active
                          objective = "original"

                          reason = ""
                          evidence = [] }

                    let initial, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session { session with goal = Some goal }))
                            (ClientState.create (absolutePath "/project") "main")

                    let editing, _ = apply ClientAction.BeginGoalEdit initial

                    Expect.equal
                        (ClientState.panelEditor PanelField.GoalObjective "" editing).Text
                        "original"
                        "objective prefilled"

                    let revised =
                        { goal with
                            revision = 3L
                            objective = "other client" }

                    let changed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        revision = 1L
                                        goal = Some revised }
                            ))
                            editing

                    let blocked, effects = apply ClientAction.ApplyGoalEdit changed
                    Expect.isEmpty effects "revision change pauses application"

                    Expect.isTrue
                        ((ClientState.panelState blocked).goalEdit.NeedsReview(Some 3L))
                        "new revision is identified"

                    let reviewed, _ = apply ClientAction.ReviewGoalEdit blocked
                    let applied, effects = apply ClientAction.ApplyGoalEdit reviewed

                    let payload =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(ControlRequest(_, body)) -> Some body
                            | _ -> None)

                    Expect.equal
                        (payload.GetProperty("expected_revision").GetInt64())
                        3L
                        "submission carries the reviewed revision"

                    Expect.equal (ClientJson.text "objective" payload) "original" "local edit remains intact"

                    let pendingId = applied.pending |> Map.toList |> List.last |> fst

                    let rejected, refresh =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some pendingId
                                      session = None
                                      text = "Goal changed." }
                            ))
                            applied

                    Expect.isTrue
                        (refresh
                         |> List.exists (function
                             | ClientEffect.Send(Request.Sessions(_, query)) -> query.session_id = Some "s"
                             | _ -> false))
                        "conflict refreshes the authoritative goal"

                    Expect.isTrue
                        (ClientState.panelState rejected).goalEdit.isEditing
                        "server conflict preserves edit mode"

                    Expect.equal
                        (ClientState.panelEditor (PanelField.GoalObjective) "" rejected).Text
                        "original"
                        "server conflict preserves the draft"

                    Expect.isFalse (fst (payload.TryGetProperty "requirements")) "no automatic check configuration"

                    Expect.isFalse (fst (payload.TryGetProperty "deadline")) "no Goal deadline"
                    Expect.isTrue (applied.pending.Count > 0) "control awaits admission"

                testCase "attention opens a server-filtered Sessions view and restores prior filters"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let model =
                        { PanelViewState.Empty with
                            stateFilter = Some SessionRunState.Running }

                    let initial, _ = apply (ClientAction.OpenPanel PanelKind.Sessions) initial
                    let page = initial.panel.Value.viewIdentity

                    let initial =
                        initial
                        |> ClientEditors.setText (EditorKey.Page(page, PanelField.SessionQuery)) "keep"
                        |> ClientEditors.setText
                            (EditorKey.Page(page, PanelField.DirectoryFilter))
                            (absolutePath "/project")

                    let initial =
                        ClientPanels.update initial.activePanel.Value (fun panel -> { panel with view = model }) initial

                    let initial, _ = apply ClientAction.ClosePanel initial
                    let opened, effects = apply ClientAction.OpenAttention initial

                    let payload =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(_, body)) -> Some body
                            | _ -> None)

                    Expect.isTrue payload.attention_only "server filters before paging"
                    Expect.equal payload.query (Some "") "attention shows the full set"
                    let closed, _ = apply ClientAction.ClosePanel opened
                    let reopened, _ = apply (ClientAction.OpenPanel PanelKind.Sessions) closed
                    let restored = ClientState.pageState reopened

                    Expect.equal
                        (ClientState.pageText PanelField.SessionQuery "" reopened)
                        "keep"
                        "prior search is restored"

                    Expect.equal
                        (ClientState.pageText PanelField.DirectoryFilter "" reopened)
                        (absolutePath "/project")
                        "prior directory is restored"

                    Expect.equal restored.stateFilter (Some SessionRunState.Running) "prior state filter is restored"

                testCase "archived selection hydrates exact metadata before local shell use"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/client-cwd") "draft"
                    let selected, effects = apply (ClientAction.SelectSession "archived") initial

                    let requestId, payload =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal payload.session_id (Some "archived") "exact Session identity is queried"
                    Expect.isTrue payload.include_ended "ended Session is included"

                    Expect.equal
                        (ClientState.conversation selected).workdir
                        ""
                        "client cwd is not used as archived metadata"

                    Expect.isNone (ClientState.selectedSession selected) "metadata is pending"

                    let refused, shellEffects = apply (ClientAction.RunShell("shell", "pwd")) selected
                    Expect.isEmpty shellEffects "local command waits for the real directory"
                    Expect.stringContains refused.notice.Value "metadata" "refusal explains the prerequisite"

                    let archived =
                        { session with
                            session = "archived"
                            selector = "archived"
                            state = SessionRunState.Ended
                            binding =
                                { session.binding with
                                    workdir = (absolutePath "/archived-work") } }

                    let response = HostJson.serializeToElement {| entries = [| archived |] |}

                    let hydrated, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(QueryResponseFixtures.notification ("sessions", requestId, response)))
                            refused

                    Expect.equal
                        (ClientState.selectedSession hydrated).Value.binding.workdir
                        (absolutePath "/archived-work")
                        "snapshot is exact"

                    Expect.equal
                        (ClientState.conversation hydrated).workdir
                        (absolutePath "/archived-work")
                        "binding reaches conversation"

                    let _, shellEffects = apply (ClientAction.RunShell("shell", "pwd")) hydrated

                    Expect.isTrue
                        (shellEffects
                         |> List.exists (function
                             | ClientEffect.RunShell(_, _, directory, _, _) ->
                                 directory = (absolutePath "/archived-work")
                             | _ -> false))
                        "local command uses the archived Session directory"

                testCase "metadata queries reject snapshots without synchronization boundaries"
                <| fun () ->
                    let selected, effects =
                        ClientState.create (absolutePath "/project") "draft"
                        |> apply (ClientAction.SelectSession "s")

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(id, _)) -> Some id
                            | _ -> None)

                    for missing in [ "history_position"; "active_calls" ] do
                        let entry =
                            System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize session)
                            |> Option.ofObj
                            |> Option.get

                        entry.AsObject().Remove missing |> ignore

                        let response =
                            JsonFixture.objectValue [ "entries", HostJson.serializeToElement [| entry |] ]

                        let rejected, effects =
                            (ClientTransition.update 120 40)
                                (ClientEvent.Received(QueryResponseFixtures.notification ("sessions", id, response)))
                                selected

                        Expect.isNone
                            (ClientState.selectedSession rejected)
                            "invalid metadata cannot establish a snapshot"

                        Expect.isSome rejected.notice "metadata failure is visible"
                        Expect.isEmpty effects "invalid metadata cannot start history repair"

                testCase "empty or late archived metadata cannot invent or replace a live binding"
                <| fun _ ->
                    let selected, effects =
                        ClientState.create (absolutePath "/client-cwd") "draft"
                        |> apply (ClientAction.SelectSession "archived")

                    let requestId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(id, _)) -> Some id
                            | _ -> None)

                    let empty = HostJson.serializeToElement {| entries = Array.empty<obj> |}

                    let unavailable, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(QueryResponseFixtures.notification ("sessions", requestId, empty)))
                            selected

                    Expect.isNone (ClientState.selectedSession unavailable) "empty exact lookup stays unavailable"
                    Expect.equal (ClientState.conversation unavailable).workdir "" "no cwd fallback"
                    Expect.isSome (ClientState.metadataFailure "archived" unavailable) "failure supports retry"

                    let retrying, effects =
                        apply ClientAction.RefreshSelectedSessionMetadata unavailable

                    let retryId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(id, _)) -> Some id
                            | _ -> None)

                    let live =
                        { session with
                            session = "archived"
                            selector = "archived"
                            revision = 2L
                            binding =
                                { session.binding with
                                    workdir = (absolutePath "/live-work") } }

                    let updated, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session live)) retrying

                    Expect.isNone (ClientState.metadataFailure "archived" updated) "live metadata resolves the failure"
                    Expect.isNone updated.notice "the resolved metadata failure disappears from notices too"

                    let stale =
                        { live with
                            revision = 1L
                            binding =
                                { live.binding with
                                    workdir = (absolutePath "/old-work") } }

                    let response = HostJson.serializeToElement {| entries = [| stale |] |}

                    let afterLate, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(QueryResponseFixtures.notification ("sessions", retryId, response)))
                            updated

                    Expect.equal
                        (ClientState.selectedSession afterLate).Value.binding.workdir
                        (absolutePath "/live-work")
                        "late lookup cannot replace live metadata"

                testCase "visiting a child source routes by identity and Back returns to the originating Session"
                <| fun _ ->
                    let initial, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create (absolutePath "/project") "main")

                    let child =
                        { session with
                            session = "child"
                            selector = "child"
                            parent = Some "s"
                            budget_owner = "s" }

                    let initial, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session child)) initial

                    let origin, _ = apply (ClientAction.OpenPanel PanelKind.Status) initial

                    let visited, _ =
                        apply (ClientAction.VisitSession("child", ClientAction.OpenPanel PanelKind.Budget)) origin

                    Expect.equal visited.selected "child" "child is the explicit target"
                    Expect.equal visited.panel.Value.name PanelKind.Budget "destination opens on child"

                    let returning =
                        { visited with
                            interaction =
                                { visited.interaction with
                                    navigation =
                                        [ { owner = "main"
                                            pageId = origin.activePanel.Value
                                            focus =
                                              { key = None
                                                region = FocusRegion.Panel } } ] } }

                    let closed, _ = apply ClientAction.ClosePanel returning
                    Expect.equal closed.selected "main" "Back restores the original Session before panel navigation"

                testCase "cross-session source returns to Sessions search, focus, and draft"
                <| fun _ ->
                    let step action state =
                        let next, _ = apply action state
                        next

                    let initial, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create (absolutePath "/project") "main")

                    let child =
                        { session with
                            session = "child"
                            selector = "child"
                            parent = Some "s" }

                    let initial, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session child)) initial

                    let editor = TextEditor("unsent guidance").SetCursor(5)
                    let initial = withEditor (EditorKey.Message "main") editor initial
                    let sessions = step (ClientAction.OpenPanel PanelKind.Sessions) initial
                    let page = sessions.panel.Value.viewIdentity

                    let sessions =
                        sessions
                        |> ClientEditors.setText (EditorKey.Page(page, PanelField.SessionQuery)) "child"
                        |> ClientEditors.setText
                            (EditorKey.Page(page, PanelField.DirectoryFilter))
                            (absolutePath "/project")

                    let model =
                        { (ClientState.pageState sessions) with
                            focusedSessionId = Some "child" }

                    let sessions =
                        { sessions with
                            panels =
                                sessions.panels.Add(
                                    sessions.activePanel.Value,
                                    { sessions.panel.Value with
                                        view = model }
                                )
                            interaction =
                                { sessions.interaction with
                                    terminal =
                                        { sessions.interaction.terminal with
                                            FocusedKey = "sessions:row:child"
                                            FocusedRegion = "panel" } } }

                    let visited =
                        step (ClientAction.VisitSession("child", ClientAction.OpenPanel PanelKind.Goal)) sessions

                    Expect.equal visited.selected "child" "source visits child"
                    let returned = step ClientAction.ClosePanel visited
                    Expect.equal returned.selected "main" "Back returns to original Session"

                    Expect.equal
                        (returned.panel |> Option.map _.name)
                        (Some PanelKind.Sessions)
                        "Sessions overview returns"

                    Expect.equal (ClientState.pageText PanelField.SessionQuery "" returned) "child" "search remains"

                    Expect.equal
                        (ClientState.pageText PanelField.DirectoryFilter "" returned)
                        (absolutePath "/project")
                        "filter remains"

                    Expect.equal (ClientState.pageState returned).focusedSessionId (Some "child") "selected row remains"

                    Expect.equal returned.interaction.terminal.FocusedKey "sessions:row:child" "focus remains"

                    Expect.equal
                        returned.interaction.editors[(EditorKey.Message "main")].Text
                        editor.Text
                        "draft remains"

                    Expect.equal
                        returned.interaction.editors[(EditorKey.Message "main")].Cursor
                        editor.Cursor
                        "draft cursor remains"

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
                                            FocusedRegion = "conversation" } } }

                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Search) initial

                    Expect.equal opened.interaction.panelOrigin (Some(ClientNavigation.origin initial)) "origin saved"
                    Expect.equal opened.interaction.terminal.FocusedRegion "panel" "panel receives focus intent"
                    Expect.equal opened.interaction.terminal.FocusedKey "" "old control key is not reused"

                    let closed, _ = apply ClientAction.ClosePanel opened

                    Expect.equal closed.interaction.terminal.FocusedKey "conversation-item" "origin key restored"
                    Expect.equal closed.interaction.terminal.FocusedRegion "conversation" "origin region restored"
                    Expect.isNone closed.interaction.panelOrigin "saved origin consumed"

                testCase "invalid preferences preserve the unapplied draft for correction"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let draft =
                        { initial.interaction.preferences with
                            avatar =
                                Some
                                    { Model = "relative-model.pmx"
                                      Toons = None
                                      Materials = None
                                      Motion = None
                                      Font = None
                                      Graphics = Galatea.Avatar.AvatarGraphics.Off
                                      Glyphs = Galatea.Avatar.AvatarGlyphMode.Full
                                      Layout = Galatea.Avatar.AvatarStageMode.Split
                                      Gpu = None
                                      Lighting = Galatea.Avatar.AvatarLighting.Studio
                                      RenderFps = 30.
                                      OutputFps = 30. } }

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    preferencesDraft = Some draft } }

                    let rejected, effects = apply (ClientAction.ChangePreferences(draft, true)) initial
                    Expect.isEmpty effects "invalid preferences are not persisted"

                    Expect.equal
                        rejected.interaction.preferences
                        initial.interaction.preferences
                        "effective preferences are retained"

                    Expect.equal rejected.interaction.preferencesDraft (Some draft) "failed draft can be corrected"

                    let accepted, _ =
                        apply (ClientAction.ChangePreferences(ClientPreferences.defaults, false)) rejected

                    Expect.isNone accepted.interaction.preferencesDraft "successful application consumes the draft"

                testCase "utility and settings return to the originating browser and focus"
                <| fun _ ->
                    let step action state =
                        let next, _ = apply action state
                        next

                    let initial = ClientState.create (absolutePath "/project") "main"
                    let browser = step (ClientAction.OpenPanel PanelKind.Sessions) initial

                    let browser =
                        { browser with
                            interaction =
                                { browser.interaction with
                                    terminal =
                                        { browser.interaction.terminal with
                                            FocusedKey = "sessions:list"
                                            FocusedRegion = "panel" } } }

                    let status = step (ClientAction.OpenPanel PanelKind.Status) browser
                    use page = JsonDocument.Parse "{\"entries\":[{\"session\":\"retained-session\"}]}"

                    let response =
                        ClientEvent.Received(
                            QueryResponseFixtures.notification (
                                "sessions",
                                browser.panel.Value.request.Value,
                                page.RootElement
                            )
                        )

                    let received, _ = (ClientTransition.update 120 40) response status

                    Expect.equal
                        received.panel.Value.name
                        PanelKind.Status
                        "background browser response cannot replace the utility"

                    let restored = step ClientAction.ClosePanel received

                    Expect.isTrue
                        (restored.panel.Value.sessionRows.ContainsKey "retained-session")
                        "return reconciles the accepted background page"

                    Expect.equal
                        (restored.panel |> Option.map _.name)
                        (Some PanelKind.Sessions)
                        "Back restores the browser"

                    Expect.equal
                        restored.interaction.terminal.FocusedKey
                        "sessions:list"
                        "identity focus survives inspection"

                    let settings = step (ClientAction.OpenPanel PanelKind.Settings) browser
                    let restored = step ClientAction.ClosePanel settings

                    Expect.equal
                        (restored.panel |> Option.map _.name)
                        (Some PanelKind.Sessions)
                        "Settings Back restores actual origin"

                    Expect.equal restored.interaction.terminal.FocusedKey "sessions:list" "Settings restores focus"
                    let conversation = step ClientAction.ShowConversation settings
                    Expect.isNone conversation.panel "explicit conversation destination does not restore a browser"
                    Expect.isEmpty conversation.interaction.navigation "explicit destination consumes origin"
                    let settingsFromStatus = step (ClientAction.OpenPanel PanelKind.Settings) status

                    let helpPanel = step (ClientAction.OpenPanel PanelKind.Help) settingsFromStatus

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
                        (Some PanelKind.Sessions)
                        "the prior browser return path is preserved"

                    let covered =
                        settingsFromStatus
                        |> step (ClientAction.OpenPanel PanelKind.Help)
                        |> step (ClientAction.OpenPanel PanelKind.Status)

                    let received, _ = (ClientTransition.update 120 40) response covered
                    let afterStatus = step ClientAction.ClosePanel received

                    Expect.equal
                        (afterStatus.panel |> Option.map _.name)
                        (Some PanelKind.Help)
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
                        (Some PanelKind.Sessions)
                        "the earlier return stack survives"

                    Expect.isTrue
                        (restored.panel.Value.sessionRows.ContainsKey "retained-session")
                        "deeply covered browser accepts its response once"

                    Expect.isEmpty restored.interaction.navigation "all return frames were consumed"


                testCase "opening settings focuses its interactive list directly instead of Back"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Settings) initial

                    let focused = opened

                    let target key region =
                        { Key = key
                          Region = region
                          Bounds = Rect.Empty
                          IsEditor = region = "composer"
                          SkipVerticalNavigation = false }

                    let targets =
                        [ target "settings:button:Back" "panel"
                          target "settings:button:Status" "panel"
                          target "settings:button:Config" "panel"
                          target "settings:button:Tools" "panel"
                          target "settings:list:settings-fields" "panel"
                          target "main:message" "composer" ]

                    Expect.equal focused.interaction.terminal.FocusedRegion "panel" "panel is the requested region"

                    Expect.equal focused.interaction.terminal.FocusedKey "" "old composer key is cleared"

                    Expect.equal
                        (ClientNavigation.fallback focused "panel" targets |> Option.map _.Key)
                        (Some "settings:list:settings-fields")
                        "Settings opens directly onto its parameter list"

                testCase "reference capture closes its matching panel in one state transition"
                <| fun _ ->
                    let id = "capture-request"

                    let request =
                        Request.Workspace(
                            id,
                            { target = WorkspaceTarget.Directory(absolutePath "/project")
                              action = WorkspaceAction.CaptureFile((absolutePath "/project/file"), 0L, None, None) }
                        )

                    let initial = ClientState.create (absolutePath "/project") "main"
                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Reference) initial

                    let opened =
                        { opened with
                            interaction =
                                { opened.interaction with
                                    referenceOrigin = Some("main", 4)
                                    editors =
                                        Map.ofList [ (EditorKey.Message "main"), TextEditor("see @file").SetCursor 6 ] } }

                    let waiting, _ = apply (ClientAction.SendRequest request) opened
                    Expect.equal waiting.panel.Value.request (Some id) "capture request belongs to panel"

                    use payload =
                        JsonDocument.Parse(
                            (WorkspaceResponseFixtures.captureFile "token-1" (absolutePath "/project/file") "content")
                                .GetRawText()
                        )

                    let received, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                WorkspaceResponseFixtures.notification
                                    WorkspaceOperation.Capture
                                    (id)
                                    (payload.RootElement)
                            ))
                            waiting

                    Expect.isEmpty effects "capture completion needs no host follow-up"

                    Expect.equal
                        received.interaction.editors[(EditorKey.Message "main")].Text
                        "see "
                        "accepted token alone is replaced by the reference chip"

                    Expect.isNone received.panel "matching reference panel closes"
                    Expect.isNone received.interaction.referenceOrigin "insertion origin is consumed"
                    Expect.equal received.conversations["main"].references[0].token "token-1" "reference is retained"
                    let closed, _ = apply ClientAction.ClosePanel waiting

                    let closed =
                        { closed with
                            interaction =
                                { closed.interaction with
                                    referenceOrigin = None } }

                    let received, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                WorkspaceResponseFixtures.notification
                                    WorkspaceOperation.Capture
                                    (id)
                                    (payload.RootElement)
                            ))
                            closed

                    Expect.equal
                        received.conversations["main"].references[0].token
                        "token-1"
                        "an accepted capture survives closing its picker"

                    Expect.equal
                        received.interaction.editors[(EditorKey.Message "main")].Text
                        "see "
                        "accepted token is removed from the original unchanged draft"


                testCase "reference capture cannot change a newer composer draft"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Reference) initial
                    let editor = TextEditor("see @file")

                    let opened =
                        { opened with
                            interaction =
                                { opened.interaction with
                                    referenceOrigin = Some("main", 4)
                                    editors = Map.ofList [ (EditorKey.Message "main"), editor ] } }

                    let request =
                        Request.Workspace(
                            "stale-capture",
                            { target = WorkspaceTarget.Directory(absolutePath "/project")
                              action = WorkspaceAction.CaptureFile((absolutePath "/project/file"), 0L, None, None) }
                        )

                    let waiting, _ = apply (ClientAction.SendRequest request) opened

                    let newer =
                        { waiting with
                            interaction =
                                { waiting.interaction with
                                    editors = Map.ofList [ (EditorKey.Message "main"), editor.Insert "-new" ] } }

                    use payload =
                        JsonDocument.Parse(
                            (WorkspaceResponseFixtures.captureFile "late-token" (absolutePath "/project/file") "content")
                                .GetRawText()
                        )

                    let received, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                WorkspaceResponseFixtures.notification
                                    WorkspaceOperation.Capture
                                    ("stale-capture")
                                    (payload.RootElement)
                            ))
                            newer

                    Expect.equal
                        received.interaction.editors[(EditorKey.Message "main")].Text
                        "see @file-new"
                        "newer draft survives"

                    Expect.isEmpty (ClientState.conversation received).references "late capture is not attached"

                testCase "pending capture keeps its draft until the reference can be sent"
                <| fun _ ->
                    let editor = TextEditor("Inspect these files")

                    let ready = WorkspaceResponseFixtures.captured "ready-token" "ready.txt" ""

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let view = initial.conversations["main"]

                    let initial =
                        { initial with
                            conversations = initial.conversations.Add("main", { view with references = [ ready ] }) }

                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Reference) initial

                    let request =
                        Request.Workspace(
                            "capture-1",
                            { target = WorkspaceTarget.Directory(absolutePath "/project")
                              action = WorkspaceAction.CaptureFile((absolutePath "/project/file"), 0L, None, None) }
                        )

                    let waiting, _ = apply (ClientAction.SendRequest request) opened
                    let closed, _ = apply ClientAction.ClosePanel waiting

                    let blocked, effects =
                        apply
                            (ClientAction.SubmitDraft(
                                "message-1",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                [ ready ]
                            ))
                            closed

                    Expect.isEmpty effects "capture in progress prevents local message admission"
                    Expect.isFalse (blocked.pending.ContainsKey "message-1") "message was not queued"

                    Expect.equal
                        blocked.interaction.editors[(EditorKey.Message "main")].Text
                        editor.Text
                        "text is retained"

                    Expect.equal
                        blocked.interaction.editors[(EditorKey.Message "main")].Version
                        editor.Version
                        "revision is retained"

                    Expect.equal blocked.conversations["main"].references [ ready ] "existing reference remains ready"

                    Expect.isTrue
                        (blocked.notice
                         |> Option.exists (fun notice -> notice.Contains("capture", StringComparison.OrdinalIgnoreCase)))
                        "notice explains the capture wait"

                    use payload =
                        JsonDocument.Parse(
                            (WorkspaceResponseFixtures.captureFile
                                "captured-token"
                                (absolutePath "/project/file")
                                "content")
                                .GetRawText()
                        )

                    let captured, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                WorkspaceResponseFixtures.notification
                                    WorkspaceOperation.Capture
                                    ("capture-1")
                                    (payload.RootElement)
                            ))
                            blocked

                    Expect.equal
                        (captured.conversations["main"].references |> List.map _.token)
                        [ "ready-token"; "captured-token" ]
                        "capture completes into its original unsent draft"

                    let submitted, effects =
                        apply
                            (ClientAction.SubmitDraft(
                                "message-1",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                captured.conversations["main"].references
                            ))
                            captured

                    Expect.equal
                        (message effects).captures
                        [ "ready-token"; "captured-token" ]
                        "both references are sent"

                    Expect.equal
                        submitted.interaction.editors[(EditorKey.Message "main")].Text
                        ""
                        "accepted draft clears"

                    Expect.isEmpty submitted.conversations["main"].references "sent references leave the composer"

                testCase "pending capture in one conversation does not block another"
                <| fun _ ->
                    let request =
                        Request.Workspace(
                            "capture-main",
                            { target = WorkspaceTarget.Directory(absolutePath "/project")
                              action = WorkspaceAction.CaptureFile((absolutePath "/project/file"), 0L, None, None) }
                        )

                    let initial = ClientState.create (absolutePath "/project") "main"
                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Reference) initial
                    let waiting, _ = apply (ClientAction.SendRequest request) opened
                    let other, _ = apply (ClientAction.NewSession "other") waiting
                    let editor = TextEditor("Other conversation")
                    let other = other |> withEditor (EditorKey.Message "other") editor

                    let submitted, effects =
                        apply
                            (ClientAction.SubmitDraft(
                                "message-other",
                                "other",
                                (EditorKey.Message "other"),
                                editor.Text,
                                editor.Version,
                                []
                            ))
                            other

                    Expect.equal (Message.selector (message effects)) (Some "other") "other conversation sends normally"
                    Expect.equal submitted.interaction.editors[(EditorKey.Message "other")].Text "" "other draft clears"
                    Expect.isTrue (submitted.pending.ContainsKey "capture-main") "main capture remains pending"

                testCase "empty draft with only a pending capture reports the wait"
                <| fun _ ->
                    let editor = TextEditor()

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Reference) initial

                    let request =
                        Request.Workspace(
                            "capture-empty",
                            { target = WorkspaceTarget.Directory(absolutePath "/project")
                              action = WorkspaceAction.CaptureFile((absolutePath "/project/file"), 0L, None, None) }
                        )

                    let waiting, _ = apply (ClientAction.SendRequest request) opened
                    let closed, _ = apply ClientAction.ClosePanel waiting

                    let blocked, effects =
                        apply
                            (ClientAction.SubmitDraft(
                                "message-empty",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                []
                            ))
                            closed

                    Expect.isEmpty effects "empty draft does not send while capture is pending"
                    Expect.isFalse (blocked.pending.ContainsKey "message-empty") "empty message was not queued"

                    Expect.equal
                        blocked.interaction.editors[(EditorKey.Message "main")].Version
                        editor.Version
                        "editor is untouched"

                    Expect.isTrue
                        (blocked.notice
                         |> Option.exists (fun notice -> notice.Contains("capture", StringComparison.OrdinalIgnoreCase)))
                        "notice explains why empty draft is waiting"

                testCase "capture failure keeps the draft and permits an explicit resend"
                <| fun _ ->
                    let editor = TextEditor("Inspect the file")

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> withEditor (EditorKey.Message "main") editor

                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Reference) initial

                    let request =
                        Request.Workspace(
                            "capture-failed",
                            { target = WorkspaceTarget.Directory(absolutePath "/project")
                              action = WorkspaceAction.CaptureFile((absolutePath "/project/file"), 0L, None, None) }
                        )

                    let waiting, _ = apply (ClientAction.SendRequest request) opened

                    let failed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "capture-failed"
                                      session = None
                                      text = "source changed" }
                            ))
                            waiting

                    Expect.equal
                        failed.interaction.editors[(EditorKey.Message "main")].Text
                        editor.Text
                        "failed capture keeps text"

                    Expect.equal
                        failed.interaction.editors[(EditorKey.Message "main")].Version
                        editor.Version
                        "failed capture keeps revision"

                    Expect.isEmpty failed.conversations["main"].references "failed capture creates no reference"

                    let dismissed, _ = apply ClientAction.ClosePanel failed

                    let submitted, effects =
                        apply
                            (ClientAction.SubmitDraft(
                                "message-after-failure",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                []
                            ))
                            dismissed

                    Expect.equal
                        (message effects).captures
                        []
                        "operator can explicitly send without the failed reference"

                    Expect.equal
                        submitted.interaction.editors[(EditorKey.Message "main")].Text
                        ""
                        "explicit send clears text"

                testCase "old capture response does not close a reopened reference picker"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Reference) initial

                    let request =
                        Request.Workspace(
                            "old-capture",
                            { target = WorkspaceTarget.Directory(absolutePath "/project")
                              action = WorkspaceAction.CaptureFile((absolutePath "/project/file"), 0L, None, None) }
                        )

                    let waiting, _ = apply (ClientAction.SendRequest request) opened
                    let closed, _ = apply ClientAction.ClosePanel waiting
                    let reopened, _ = apply (ClientAction.OpenPanel PanelKind.Reference) closed

                    use payload =
                        JsonDocument.Parse(
                            (WorkspaceResponseFixtures.captureFile "old-token" (absolutePath "/project/file") "content")
                                .GetRawText()
                        )

                    let received, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                WorkspaceResponseFixtures.notification
                                    WorkspaceOperation.Capture
                                    ("old-capture")
                                    (payload.RootElement)
                            ))
                            reopened

                    Expect.equal
                        (received.panel |> Option.map _.name)
                        (Some PanelKind.Reference)
                        "new picker stays open"

                    Expect.equal received.panel.Value.request None "old request does not own the new picker"

                    Expect.equal
                        received.conversations["main"].references[0].token
                        "old-token"
                        "capture stays with draft"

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
                        (ClientTransition.update 120 40)
                            (ClientEvent.GitBranchRead("main", firstId, (absolutePath "/project"), Some "old"))
                            refreshed

                    Expect.isNone (ClientState.gitBranch afterOld) "old directory result cannot apply"

                    let afterNew, _ =
                        (ClientTransition.update 120 40)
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
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) pending

                    let late, _ =
                        (ClientTransition.update 120 40)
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

                    Expect.isNone (ClientState.gitBranch current) "no branch is guessed from Session metadata" ] ]
