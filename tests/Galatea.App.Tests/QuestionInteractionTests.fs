module Galatea.App.QuestionInteractionTests

open System
open System.Collections.Concurrent
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Expecto
open Galatea.TestSupport
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

let private ok =
    function
    | Ok value -> value
    | Error detail -> failtestf "%A" detail

let private question =
    { id = "question-1"
      text = "Which implementation should I use?"
      options = [ "Small"; "Full" ] }

let private snapshot question =
    { QueryResponseFixtures.snapshot "session" with
        selector = "main"
        revision = 1L
        question = question }

let private update event state =
    ClientTransition.update 80 24 event state

let private act action state = update (ClientEvent.Act action) state

let private receive snapshot state =
    update (ClientEvent.Received(Notification.Session snapshot)) state

let private initialWith question =
    let state = ClientState.create (TestPaths.absolutePath "/project") "main"
    receive (snapshot (Some question)) { state with connected = true } |> fst

let private initial () = initialWith question

let private answers effects =
    effects
    |> List.choose (function
        | ClientEffect.Send(Request.Answer _ as request) -> Some request
        | _ -> None)

let private inspect columns lines initial verify =
    let mutable state = initial
    let mutable invalidate = ignore
    let effects = ConcurrentQueue<ClientEffect>()

    let dispatch action =
        let next, output =
            ClientTransition.update columns lines (ClientEvent.Act action) state

        state <- next
        output |> List.iter effects.Enqueue
        invalidate ()

    let panels =
        TerminalPanels
            { target = "main"
              current = (fun () -> state)
              dispatch = dispatch
              append = (fun _ _ -> ())
              palette = (fun () -> TerminalTheme.create None)
              reconnect = ignore
              openLink = ignore
              revealResult = ignore }

    let presentation = TestPresentation(columns, lines)
    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

    let app, running =
        startView presentation (fun () -> panels.Render(state, width = columns, height = lines)) timeout.Token

    invalidate <- app.Invalidate

    try
        verify presentation timeout.Token (fun () -> state, effects.ToArray() |> Array.toList)
    finally
        stopView app running

let tests =
    testList
        "question interaction"
        [ testList
              "unit"
              [ testCase "snapshots round trip full questions and reject malformed choices"
                <| fun () ->
                    let node = JsonSerializer.SerializeToNode(snapshot (Some question)) |> nonNull

                    let decode () =
                        use doc = JsonDocument.Parse(node.ToJsonString()) in SessionSnapshot.decode doc.RootElement

                    Expect.equal (decode () |> ok).question (Some question) "question survives transport"
                    let current = node["question"] |> nonNull
                    current["options"] <- JsonSerializer.SerializeToNode [ "same"; "same" ]
                    Expect.isError (decode ()) "duplicate choices rejected"
                    node.AsObject().Remove "question" |> ignore
                    Expect.isNone (decode () |> ok).question "legacy snapshot has no question"
                testCase "new question opens only without an existing draft or panel"
                <| fun () ->
                    let state = initial ()

                    Expect.equal
                        (state.panel |> Option.map _.name)
                        (Some PanelKind.Question)
                        "empty composer can show the question"

                    Expect.isEmpty
                        (state.pending
                         |> Map.toList
                         |> List.filter (fun (_, pending) ->
                             match pending.request with
                             | Request.Answer _ -> true
                             | _ -> false))
                        "focus is not an answer"

                    let baseState = ClientState.create (TestPaths.absolutePath "/project") "main"
                    let editorKey = EditorKey.composer "main" false

                    let draft, _ =
                        act
                            (ClientAction.SetEditor(editorKey, TextEditor "unfinished message"))
                            { baseState with connected = true }

                    let next, _ = receive (snapshot (Some question)) draft
                    Expect.isNone next.panel "incoming question does not steal a nonempty composer"
                    Expect.equal next.interaction.editors[editorKey].Text "unfinished message" "message draft preserved"
                    let opened, _ = act (ClientAction.OpenPanel PanelKind.Question) next
                    let closed, effects = act ClientAction.ClosePanel opened
                    Expect.isEmpty (answers effects) "Back never answers"

                    Expect.equal
                        closed.interaction.editors[editorKey].Text
                        "unfinished message"
                        "closing question preserves message"
                testCase "answer retries retain identity and text without automatic resubmission"
                <| fun () ->
                    let sent, effects =
                        act (ClientAction.AnswerQuestion("session", question.id, "Full")) (initial ())

                    let request = answers effects |> List.exactlyOne
                    let id = Request.id request

                    let repeated, duplicate =
                        act (ClientAction.AnswerQuestion("session", question.id, "Small")) sent

                    Expect.isEmpty (answers duplicate) "double Enter cannot send another answer"
                    let disconnected, _ = update (ClientEvent.Disconnected "fixture") repeated
                    Expect.equal disconnected.pending[id].request request "unknown admission retains exact answer"
                    let connected, automatic = update ClientEvent.Reconnected disconnected
                    Expect.isEmpty (answers automatic) "reconnect is not permission to resubmit"
                    let retried, effects = act (ClientAction.RetryPending id) connected
                    Expect.equal (answers effects) [ request ] "explicit retry uses the same request"

                    let failed, _ =
                        update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some id
                                      session = Some "session"
                                      text = "Rejected by fixture" }
                            ))
                            retried

                    Expect.isFalse (failed.pending.ContainsKey id) "refusal permits correction"

                    Expect.equal
                        ((ClientState.panelModel failed).text (PanelField.QuestionAnswer question.id) "")
                        "Full"
                        "refused answer stays editable"
                testCase "resolved or foreign questions cannot redirect an answer"
                <| fun () ->
                    let state = initial ()
                    let changed, _ = receive { snapshot None with revision = 2L } state

                    let _, effects =
                        act (ClientAction.AnswerQuestion("session", question.id, "Full")) changed

                    Expect.isEmpty (answers effects) "another client's answer invalidates the old panel"

                    let _, effects =
                        act (ClientAction.AnswerQuestion("other-session", question.id, "Full")) state

                    Expect.isEmpty (answers effects) "answer remains tied to its original Session"
                testCase "late answer receipt does not close another panel or erase its draft"
                <| fun () ->
                    let sent, effects =
                        act (ClientAction.AnswerQuestion("session", question.id, "Custom")) (initial ())

                    let id = answers effects |> List.exactlyOne |> Request.id
                    let other, _ = act (ClientAction.OpenPanel PanelKind.Status) sent

                    let acknowledged, _ =
                        update (ClientEvent.Received(Notification.Accepted(id, "session", "answer-entry", 2L))) other

                    Expect.equal
                        (acknowledged.panel |> Option.map _.name)
                        (Some PanelKind.Status)
                        "receipt does not steal navigation"

                    Expect.isFalse (acknowledged.pending.ContainsKey id) "receipt retires its request" ]
          testList
              "integration"
              [ testCaseOnDedicatedThread "unconfirmed answers remain reachable after closing and reconnecting"
                <| fun () ->
                    for nextQuestion in [ None; Some { question with id = "question-2" } ] do
                        let sent, effects =
                            act (ClientAction.AnswerQuestion("session", question.id, "Full")) (initial ())

                        let request = answers effects |> List.exactlyOne
                        let id = Request.id request
                        let disconnected, _ = update (ClientEvent.Disconnected "lost receipt") sent
                        let closed, _ = act ClientAction.ClosePanel disconnected

                        Expect.isNone
                            (CommandAvailability.reason closed (ClientAction.OpenPanel PanelKind.Question))
                            "recovery remains inspectable offline"

                        let connected, automatic = update ClientEvent.Reconnected closed
                        Expect.isEmpty (answers automatic) "reconnect never resubmits"

                        let synced, _ =
                            receive
                                { snapshot nextQuestion with
                                    revision = 2L }
                                connected

                        let other, _ = act (ClientAction.SelectSession "other") synced

                        Expect.isEmpty
                            (ClientState.pendingAnswers other)
                            "another conversation cannot expose this answer"

                        Expect.isNone
                            (CommandAvailability.reason synced (ClientAction.OpenPanel PanelKind.Question))
                            "recovery does not depend on a shared pending question"

                        let opened, _ = act (ClientAction.OpenPanel PanelKind.Question) synced

                        inspect 40 12 opened (fun terminal token current ->
                            terminal.TabToMetric("answer.retry:" + id, token)
                            terminal.Push "\r"

                            Expect.isTrue
                                (SpinWait.SpinUntil(
                                    (fun () -> current () |> snd |> answers |> List.isEmpty |> not),
                                    TimeSpan.FromSeconds 3.
                                ))
                                "keyboard retry remains reachable"

                            Expect.equal
                                (current () |> snd |> answers)
                                [ request ]
                                "retry preserves identity and payload"

                            let acknowledged, _ =
                                update
                                    (ClientEvent.Received(Notification.Accepted(id, "session", "answer-entry", 2L)))
                                    (fst (current ()))

                            Expect.isEmpty (ClientState.pendingAnswers acknowledged) "receipt retires recovery"

                            Expect.equal
                                (ClientState.selectedSession acknowledged |> Option.bind _.question)
                                nextQuestion
                                "old receipt cannot resolve the next question")
                testCaseOnDedicatedThread
                    "full question and similar long options remain readable with keyboard scrolling"
                <| fun () ->
                    let longQuestion =
                        { question with
                            text = String.replicate 4070 "x" + "\nQUESTION-END"
                            options = [ for index in 1..6 -> String.replicate 235 "X" + sprintf " OPTION-%d" index ] }

                    inspect 40 12 (initialWith longQuestion) (fun terminal token current ->
                        terminal.TabToMetric("question:body:display", token)
                        terminal.Push "\u001b[1;5F"

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () -> terminal.ScreenContains "OPTION-6"),
                                TimeSpan.FromSeconds 3.
                            ))
                            "reader can reach the final option suffix"

                        terminal.Push "\u001b[1;5H"

                        Expect.isTrue
                            (SpinWait.SpinUntil((fun () -> terminal.ScreenContains "xxxx"), TimeSpan.FromSeconds 3.))
                            "reader returns to the full question"

                        terminal.TabToMetric("question:list", token)
                        terminal.Push "\u001b[F\r"

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () -> current () |> snd |> answers |> List.isEmpty |> not),
                                TimeSpan.FromSeconds 3.
                            ))
                            "last choice is actionable after inspection"

                        match current () |> snd |> answers |> List.exactlyOne with
                        | Request.Answer(_, _, _, text) ->
                            Expect.equal text longQuestion.options[5] "label numbering does not change answer text"
                        | _ -> failtest "Expected answer")
                testCaseOnDedicatedThread "keyboard selects and submits choices at supported panel sizes"
                <| fun () ->
                    for columns, rows in [ 120, 40; 80, 24; 40, 12 ] do
                        inspect columns rows (initial ()) (fun terminal token current ->
                            terminal.TabToMetric("question:list", token)
                            Expect.isEmpty (current () |> snd |> answers) "focusing a choice does not submit it"
                            terminal.Push "\u001b[B\r"

                            Expect.isTrue
                                (SpinWait.SpinUntil(
                                    (fun () -> current () |> snd |> answers |> List.isEmpty |> not),
                                    TimeSpan.FromSeconds 3.
                                ))
                                "Enter submits the selected choice"

                            match current () |> snd |> answers |> List.exactlyOne with
                            | Request.Answer(_, session, identity, text) ->
                                Expect.equal
                                    (session, identity, text)
                                    ("session", question.id, "Full")
                                    "Down selected the second choice"
                            | _ -> failtest "Expected a typed answer")
                testCaseOnDedicatedThread "keyboard enters free text without changing the ordinary composer"
                <| fun () ->
                    let state = initial ()
                    let key = EditorKey.composer "main" false
                    let state, _ = act (ClientAction.SetEditor(key, TextEditor "message draft")) state

                    inspect 80 24 state (fun terminal token current ->
                        terminal.TabToMetric("question:entry:Your answer", token)
                        terminal.Push "My own choice\r"

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () -> current () |> snd |> answers |> List.isEmpty |> not),
                                TimeSpan.FromSeconds 3.
                            ))
                            "Enter submits typed text"

                        match current () |> snd |> answers |> List.exactlyOne with
                        | Request.Answer(_, _, _, text) -> Expect.equal text "My own choice" "free text is preserved"
                        | _ -> failtest "Expected answer"

                        Expect.equal
                            (fst (current ())).interaction.editors[key].Text
                            "message draft"
                            "ordinary composer is separate") ] ]
