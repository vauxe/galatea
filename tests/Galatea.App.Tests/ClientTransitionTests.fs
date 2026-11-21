module Galatea.App.ClientTransitionTests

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
      binding =
        { model = "echo"
          reasoning_effort = None
          workdir = (absolutePath "/project")
          tools = []
          permission_mode = SessionPermissionMode.Default }
      question = None
      root = "s"
      head = None
      budget_limit = None
      instance = "fixture"
      tokens_charged = 0L
      owner_host = None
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
        "client transitions"
        [ testList
              "unit"
              [ testCase "a head that moves back reloads history, ignores an older in-flight page, and keeps the draft"
                <| fun () ->
                    let step event state =
                        ClientTransition.update 120 40 event state

                    let at head =
                        ClientEvent.Received(Notification.Session { session with head = Some head })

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
                                Notification.History(id, HistoryResponseFixtures.page messages [] None)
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

                    let ignored, _ = historyPage stale 15L None [ 15L ] rewound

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
                            sessions =
                                initial.sessions.Add(
                                    session.session,
                                    { session with
                                        state = SessionRunState.Running }
                                ) }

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
                          text = String.replicate 8000 "原文" }

                    let rewinding, effects =
                        step (ClientEvent.Received(Notification.History(read, HistoryReply.InputDraft draft))) preparing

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
                        step (ClientEvent.Received(Notification.Accepted(control, "s", "control-record", 20L))) typed

                    Expect.equal
                        (ClientState.composerEditor accepted).Text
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

                    Expect.equal (ClientState.composerEditor ignored).Text "" "cancelled input is not restored"

                    for navigation in
                        [ ClientAction.OpenPanel PanelKind.Settings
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
                    Expect.equal (ClientState.composerEditor unchanged).Text "keep" "newer draft stays exact"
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

                testCase "queued input joins the path after the turn it followed and is not a rewind"
                <| fun () ->
                    let receive notification state =
                        ClientTransition.update 100 30 (ClientEvent.Received notification) state |> fst

                    let message record state =
                        receive (Notification.Message record) state

                    let at head state =
                        receive (Notification.Session { session with head = Some head }) state

                    // M arrives while the step runs (sequence 2), then joins the path after the result (sequence 4).
                    let queued =
                        { HistoryResponseFixtures.user "s" "m" None 2L "while working" with
                            queued = true }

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
                        |> message
                            { queued with
                                queued = false
                                parent = Some "r" }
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

                testCase "an abandoned branch read after reconnecting leaves the path and its rows disappear"
                <| fun () ->
                    let receive notification state =
                        ClientTransition.update 100 30 (ClientEvent.Received notification) state |> fst

                    let message record state =
                        receive (Notification.Message record) state

                    let state =
                        ClientState.create (absolutePath "/project") "main"
                        |> receive (Notification.Session { session with head = Some "x" })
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

                testCase "cut tool output is partial and history restores the Calls of its tasks"
                <| fun () ->
                    let cut =
                        { HistoryResponseFixtures.outcome OutcomeKind.Returned "first 4 KiB" with
                            complete = false }

                    let assistant =
                        HistoryResponseFixtures.assistant
                            "s"
                            "a"
                            None
                            1L
                            ""
                            [ HistoryResponseFixtures.call "c1" "run" "{}"
                              HistoryResponseFixtures.call "c2" "run" "{}" ]

                    let items =
                        RecordProjection.items
                            [ assistant; HistoryResponseFixtures.finished "s" "r" (Some "a") 2L "c1" cut ]
                            []

                    Expect.equal
                        (items |> List.find (fun item -> item.id = "call:a/c1") |> _.availability)
                        ContentAvailability.Chunked
                        "a cut result is not exact"

                    let initial, effects =
                        ClientTransition.update
                            100
                            30
                            (ClientEvent.Received(Notification.Session { session with head = Some "a" }))
                            (ClientState.create (absolutePath "/project") "main")

                    let id, _ = historyRequest effects

                    let waiting =
                        HistoryResponseFixtures.task "s" "t2" "c2" "run" TaskRunState.Waiting None

                    let loaded, _ =
                        ClientTransition.update
                            100
                            30
                            (ClientEvent.Received(
                                Notification.History(id, HistoryResponseFixtures.page [ assistant ] [ waiting ] None)
                            ))
                            initial

                    Expect.equal
                        (loaded.calls.TryFind "a/c2" |> Option.map _.state)
                        (Some CallRunState.Blocked)
                        "a task waiting for approval restores its Call from history"

                testCase "leaving a shared host with running work asks whether to keep or stop it"
                <| fun () ->
                    let receive notification state =
                        ClientTransition.update 100 30 (ClientEvent.Received notification) state |> fst

                    let attached mode state =
                        state
                        |> receive (
                            Notification.Host
                                { instance = session.instance
                                  mode = mode }
                        )
                        |> receive (
                            Notification.Session
                                { session with
                                    state = SessionRunState.Running }
                        )

                    let shared =
                        ClientState.create (absolutePath "/project") "main" |> attached HostMode.Shared

                    let asked, effects = apply ClientAction.Quit shared

                    Expect.equal
                        (asked.panel |> Option.map _.name)
                        (Some PanelKind.Leave)
                        "running work opens the prompt"

                    Expect.isFalse (List.contains ClientEffect.Quit effects) "the prompt does not quit yet"

                    let _, kept = apply (ClientAction.Leave false) asked
                    Expect.equal kept [ ClientEffect.Quit ] "keeping the work only leaves"

                    let _, stopped = apply (ClientAction.Leave true) asked

                    Expect.equal
                        (stopped
                         |> List.choose (function
                             | ClientEffect.Send(Request.Control(_, control)) -> Some control
                             | _ -> None))
                        [ ControlRequest.Cancel "s" ]
                        "stopping cancels each running Session first"

                    Expect.equal (List.last stopped) ClientEffect.Quit "then the client leaves"

                    let standalone =
                        ClientState.create (absolutePath "/project") "main"
                        |> attached HostMode.Standalone

                    let _, direct = apply ClientAction.Quit standalone
                    Expect.equal direct [ ClientEffect.Quit ] "a standalone host stops with its client without asking"

                    let idle =
                        shared
                        |> receive (
                            Notification.Session
                                { session with
                                    state = SessionRunState.Idle }
                        )

                    let _, quiet = apply ClientAction.Quit idle
                    Expect.equal quiet [ ClientEffect.Quit ] "without running work the client leaves directly"

                testCase "reference completion searches locally and inserts the chosen path as text"
                <| fun () ->
                    let step event state =
                        ClientTransition.update 100 30 event state

                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> step (ClientEvent.Act(ClientAction.SetEditor(EditorKey.Message "main", TextEditor("see "))))
                        |> fst

                    let typed =
                        [ "@"; "n"; "o" ]
                        |> List.fold
                            (fun state part ->
                                state |> step (ClientEvent.Act(ClientAction.InsertComposerText part)) |> fst)
                            initial

                    let editor = typed.interaction.editors[EditorKey.Message "main"]

                    let _, effects =
                        typed
                        |> step (ClientEvent.ReferenceSearchDue("main", EditorKey.Message "main", editor.Version, "no"))

                    Expect.equal
                        effects
                        [ ClientEffect.SearchPaths("main", absolutePath "/project", "no") ]
                        "the due query lists the conversation directory locally"

                    let stale, _ = typed |> step (ClientEvent.PathsFound("main", "n", [ "old.txt" ]))
                    Expect.isEmpty (ClientComposer.referenceCandidates stale) "paths for an older query are ignored"

                    let found, _ =
                        typed
                        |> step (ClientEvent.PathsFound("main", "no", [ "docs/note.txt"; "notes/" ]))

                    Expect.equal
                        (ClientComposer.referenceCandidates found)
                        [ "docs/note.txt"; "notes/" ]
                        "current paths are offered"

                    let completed, effects =
                        found |> step (ClientEvent.Act(ClientAction.CompleteReference "docs/note.txt"))

                    Expect.isEmpty effects "completion needs no host request"

                    Expect.equal
                        completed.interaction.editors[EditorKey.Message "main"].Text
                        "see @docs/note.txt "
                        "the typed query is replaced by the path"

                    Expect.isNone completed.panel "the picker closes"
                    Expect.isNone completed.interaction.referenceOrigin "the insertion origin is consumed"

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
                            (LocalPaths.find root "note")
                            [ "notes/"; "notes/a.txt"; "src/Note.fs" ]
                            "matches are relative and generated directories are not searched"

                        Expect.isEmpty
                            (LocalPaths.find (System.IO.Path.Combine(root, "missing")) "")
                            "a missing directory lists nothing"
                    finally
                        System.IO.Directory.Delete(root, true)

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
                                        state = SessionRunState.Closed }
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
                            state = SessionRunState.Running }

                    let withLive, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session live)) reconnect

                    let newest =
                        { live with
                            state = SessionRunState.Closed }

                    let response = HostJson.serializeToElement {| entries = [| newest |] |}

                    let updated, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(QueryResponseFixtures.notification ("sessions", id, response)))
                            withLive

                    Expect.equal
                        updated.sessions["s"].state
                        SessionRunState.Closed
                        "a live event does not cancel a fresher query"

                testCase "disconnect labels provisional output as incomplete and committed text replaces it"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let seeded, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let streamed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Delta("s", Some "turn", false, "before")))
                            seeded

                    let offline, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") streamed

                    let partial = offline.conversations["main"].items["stream:turn"]
                    Expect.equal partial.availability (Some ContentAvailability.Partial) "loss is explicit"
                    Expect.stringContains partial.label "incomplete" "the visible label identifies the gap"
                    let online, _ = (ClientTransition.update 120 40) ClientEvent.Reconnected offline

                    let late, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Delta("s", Some "turn", false, "after")))
                            online

                    Expect.equal
                        late.conversations["main"].items[partial.id].text
                        "before"
                        "disjoint fragments are not joined"

                    let complete, _ =
                        (ClientTransition.update 120 40)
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
                                  code = ProblemCode.InvalidRequest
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

                testCase "cancellation admission follows pending requests across receipts and reconnect"
                <| fun _ ->
                    let running =
                        { session with
                            state = SessionRunState.Running }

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
                                editor.Version
                            ))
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
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version
                            ))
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
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version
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

                    Expect.equal disconnected.recoveredDrafts["request"].text "first" "old text is separate"
                testCase "rejection retains submitted text beside later input"
                <| fun _ ->
                    let editor = TextEditor("first")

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
                                editor.Version
                            ))
                            initial

                    let fresh =
                        submitted.interaction.editors[(EditorKey.Message "main")].Insert "second"

                    let typing = submitted |> withEditor (EditorKey.Message "main") fresh

                    let refused, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "request"
                                      session = None
                                      code = ProblemCode.Refused
                                      text = "refused" }
                            ))
                            typing

                    Expect.equal
                        refused.interaction.editors[(EditorKey.Message "main")].Text
                        "second"
                        "new input survives unchanged"

                    Expect.equal refused.recoveredDrafts["request"].text "first" "submitted text stays recovered"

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
                                captured.Version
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
                                      code = ProblemCode.Refused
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
                                editor.Version
                            ))
                            initial

                    let refused, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "request"
                                      session = None
                                      code = ProblemCode.Refused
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
                                editor.Version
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
                            "{\"session_id\":\"s\",\"version\":\"v2\",\"entries\":[{\"id\":\"new\",\"kind\":\"tool\",\"name\":\"new\",\"description\":\"\",\"shortened\":false}],\"cursor\":\"next\",\"binding\":{\"model\":\"test\",\"workdir\":\"/project\",\"tools\":[],\"permission_mode\":\"default\"}}"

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
                            "{\"session_id\":\"s\",\"version\":\"v3\",\"entries\":[{\"id\":\"other\",\"kind\":\"tool\",\"name\":\"other\",\"description\":\"\",\"shortened\":false}],\"binding\":{\"model\":\"test\",\"workdir\":\"/project\",\"tools\":[],\"permission_mode\":\"default\"}}"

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
                            state = SessionRunState.Closed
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

                testCase "metadata queries reject snapshots without their required members"
                <| fun () ->
                    let selected, effects =
                        ClientState.create (absolutePath "/project") "draft"
                        |> apply (ClientAction.SelectSession "s")

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(id, _)) -> Some id
                            | _ -> None)

                    let entryWithout (missing: string option) =
                        let entry =
                            System.Text.Json.Nodes.JsonNode.Parse(HostJson.serialize session)
                            |> Option.ofObj
                            |> Option.get
                            |> _.AsObject()

                        entry["activity"] <- System.Text.Json.Nodes.JsonValue.Create "idle"
                        entry["priority"] <- System.Text.Json.Nodes.JsonValue.Create 2L
                        entry["last_activity"] <- System.Text.Json.Nodes.JsonValue.Create 0L
                        missing |> Option.iter (entry.Remove >> ignore)
                        entry

                    let accepted, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification (
                                    "sessions",
                                    id,
                                    JsonFixture.objectValue
                                        [ "entries", HostJson.serializeToElement [| entryWithout None |] ]
                                )
                            ))
                            selected

                    Expect.isSome
                        (ClientState.selectedSession accepted)
                        ("a complete snapshot is accepted: " + string accepted.notice)

                    for missing in [ "root"; "context" ] do
                        let entry = entryWithout (Some missing)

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
                            root = "s"
                            head = None }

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
