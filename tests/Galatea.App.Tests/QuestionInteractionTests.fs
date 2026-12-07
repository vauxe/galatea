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
open Galatea.App.ClientPresentationFixture
open Galatea.App.TerminalInteractionTests

let private ok =
    function
    | Ok value -> value
    | Error detail -> failtestf "%O" detail

let private question =
    {
        id = "question-1"
        kind = QuestionKind.Prompt
        text = "Which implementation should I use?"
        options = [ "Small"; "Full" ]
    }

let private snapshot question =
    { QueryResponseFixtures.snapshot "session" with
        selector = "main"
        question = question
    }

let private update event state = ClientTransition.update 0L event state

let private act action state = update (ClientEvent.Act action) state

let private receive snapshot state =
    update (ClientEvent.Received(ServerFrame.Event(HostEvent.Session snapshot))) state

let private initialWith question =
    let state = ClientState.create (TestPaths.absolutePath "/project") "main"

    receive
        (snapshot (Some question))
        { state with
            connection = ConnectionState.Connected
        }
    |> fst

let private initial () = initialWith question

let private answers effects =
    effects
    |> List.choose (function
        | ClientEffect.Send(Request.Answer _ as request) -> Some request
        | _ -> None)

let private inspect columns lines initial verify =
    task {
        let mutable state = initial
        let mutable invalidate = ignore
        let effects = ConcurrentQueue<ClientEffect>()

        let dispatch action =
            let next, output = ClientTransition.update 0L (ClientEvent.Act action) state

            state <- next
            output |> List.iter effects.Enqueue
            invalidate ()

        let panels =
            {
                dispatch = dispatch
                palette = TerminalTheme.createForBackground None
            }

        let presentation = TestPresentation(columns, lines)
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

        let mutable prepared = Map.empty

        let view () =
            let frame = ClientPresentationFixture.preparePanels panels state columns lines
            prepared <- frame.readers
            frame.element

        let layoutPrepared =
            fun bounds ->
                state <-
                    ClientTransition.commitPreparedReaders prepared state
                    |> ClientPresentation.prepareReaderLayouts
                        (fun bounds reader -> reader.Layout(bounds.Width, bounds.Height))
                        (prepared |> Map.keys |> Set.ofSeq)
                        bounds

        let app =
            UiApp(
                presentation.Device,
                (fun () ->
                    { UiFrame.Plain(view ()) with
                        LayoutPrepared = layoutPrepared
                    }),
                frameCommitted = presentation.CommitFrame
            )

        presentation.Attach app
        let running = app.RunAsync timeout.Token

        invalidate <- app.Invalidate

        return!
            (Galatea.TestSupport.withAsyncCleanup
                (fun () ->
                    task {
                        return! verify presentation timeout.Token (fun () -> state, effects.ToArray() |> Array.toList)
                    })
                (fun () -> task { return! stopView app running }))
    }

let tests =
    testList
        "question interaction"
        [
            testList
                "unit"
                [
                    testCase "snapshots round trip full questions and reject wrongly typed choices"
                    <| fun () ->
                        let node = TestJson.node (snapshot (Some question)) |> nonNull

                        let decode () =
                            use doc = JsonDocument.Parse(node.ToJsonString()) in
                            (TestJson.decode ProtocolCodecs.sessionDetail) doc.RootElement

                        Expect.equal (decode () |> ok).question (Some question) "question survives transport"
                        let current = node["question"] |> nonNull
                        current["options"] <- TestJson.node [ 1; 2 ]
                        Expect.isError (decode ()) "choices must be text"
                        node.AsObject().Remove "question" |> ignore
                        Expect.isNone (decode () |> ok).question "the question is optional"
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
                                { baseState with
                                    connection = ConnectionState.Connected
                                }

                        let next, _ = receive (snapshot (Some question)) draft
                        Expect.isNone next.panel "incoming question does not steal a nonempty composer"

                        Expect.equal
                            next.interaction.editors[editorKey].Text
                            "unfinished message"
                            "message draft preserved"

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
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request id
                                            code = ProblemCode.Refused
                                            text = "Rejected by fixture"
                                        }
                                ))
                                retried

                        Expect.isFalse (failed.pending.ContainsKey id) "refusal permits correction"

                        Expect.equal
                            (ClientEditors.text (ClientState.answerEditorKey "session" question.id failed) "" failed)
                            "Full"
                            "refused answer stays editable"
                    testCase "resolved or foreign questions cannot redirect an answer"
                    <| fun () ->
                        let state = initial ()
                        let changed, _ = receive (snapshot None) state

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
                            update
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.Accepted(AdmissionKind.Answer, "session", question.id, 2L)
                                    )
                                ))
                                other

                        Expect.equal
                            (acknowledged.panel |> Option.map _.name)
                            (Some PanelKind.Status)
                            "receipt does not steal navigation"

                        Expect.isFalse (acknowledged.pending.ContainsKey id) "receipt retires its request"
                ]
            testList
                "integration"
                [
                    testCaseTask "unconfirmed answers remain reachable after closing and reconnecting"
                    <| fun () ->
                        task {
                            for nextQuestion in [ None; Some { question with id = "question-2" } ] do
                                let sent, effects =
                                    act (ClientAction.AnswerQuestion("session", question.id, "Full")) (initial ())

                                let request = answers effects |> List.exactlyOne
                                let id = Request.id request
                                let disconnected, _ = update (ClientEvent.Disconnected "lost receipt") sent
                                let closed, _ = act ClientAction.ClosePanel disconnected

                                Expect.isNone
                                    (CommandRegistry.reason closed (ClientAction.OpenPanel PanelKind.Question))
                                    "recovery remains inspectable offline"

                                let connected, automatic = update ClientEvent.Reconnected closed
                                Expect.isEmpty (answers automatic) "reconnect never resubmits"

                                let synced, _ = receive (snapshot nextQuestion) connected

                                let other, _ = act (ClientAction.SelectSession "other") synced

                                Expect.isEmpty
                                    (ClientState.pendingAnswers other)
                                    "another conversation cannot expose this answer"

                                Expect.isNone
                                    (CommandRegistry.reason synced (ClientAction.OpenPanel PanelKind.Question))
                                    "recovery does not depend on a shared pending question"

                                let opened, _ = act (ClientAction.OpenPanel PanelKind.Question) synced

                                do!
                                    inspect 40 12 opened (fun terminal token current ->
                                        task {
                                            let! awaited1 =
                                                terminal.TabToMetric("question:button:retry-answer:" + id, token)

                                            awaited1
                                            terminal.Push "\r"

                                            let! awaited1 =
                                                Galatea.TestSupport.TestWait.Until(
                                                    (fun () -> current () |> snd |> answers |> List.isEmpty |> not),
                                                    TimeSpan.FromSeconds 3.
                                                )

                                            Expect.isTrue (awaited1) "keyboard retry remains reachable"

                                            Expect.equal
                                                (current () |> snd |> answers)
                                                [ request ]
                                                "retry preserves identity and payload"

                                            let acknowledged, _ =
                                                update
                                                    (ClientEvent.Received(
                                                        ServerFrame.Reply(
                                                            id,
                                                            HostReply.Accepted(
                                                                AdmissionKind.Answer,
                                                                "session",
                                                                question.id,
                                                                2L
                                                            )
                                                        )
                                                    ))
                                                    (fst (current ()))

                                            Expect.isEmpty
                                                (ClientState.pendingAnswers acknowledged)
                                                "receipt retires recovery"

                                            return
                                                Expect.equal
                                                    (ClientState.selectedSession acknowledged |> Option.bind _.question)
                                                    nextQuestion
                                                    "old receipt cannot resolve the next question"
                                        })

                        }
                    testCaseTask "full question and similar long options remain readable with keyboard scrolling"
                    <| fun () ->
                        task {
                            let longQuestion =
                                { question with
                                    text = String.replicate 4070 "x" + "\nQUESTION-END"
                                    options =
                                        [ for index in 1..6 -> String.replicate 235 "X" + sprintf " OPTION-%d" index ]
                                }

                            do!
                                inspect 40 12 (initialWith longQuestion) (fun terminal token current ->
                                    task {
                                        let! awaited2 =
                                            task {
                                                let! scope = terminal.WaitForPanelScope token
                                                return! terminal.TabToMetric(scope.key "reader-body", token)
                                            }

                                        awaited2
                                        terminal.Push "\u001b[1;5F"

                                        let! awaited2 =
                                            Galatea.TestSupport.TestWait.Until(
                                                (fun () -> terminal.ScreenContains "OPTION-6"),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue (awaited2) "reader can reach the final option suffix"
                                        terminal.Push "\u001b[1;5H"

                                        let! awaited3 =
                                            Galatea.TestSupport.TestWait.Until(
                                                (fun () -> terminal.ScreenContains "xxxx"),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue (awaited3) "reader returns to the full question"
                                        do! terminal.TabToMetric("question:list", token)
                                        terminal.Push "\u001b[F\r"

                                        let! awaited4 =
                                            Galatea.TestSupport.TestWait.Until(
                                                (fun () -> current () |> snd |> answers |> List.isEmpty |> not),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue (awaited4) "last choice is actionable after inspection"

                                        match current () |> snd |> answers |> List.exactlyOne with
                                        | Request.Answer(_, _, _, text) ->
                                            return
                                                Expect.equal
                                                    text
                                                    longQuestion.options[5]
                                                    "label numbering does not change answer text"
                                        | _ -> return failtest "Expected answer"
                                    })

                        }
                    testCaseTask
                        "a host shell approval shows the warning before the command and submits only on selection"
                    <| fun () ->
                        task {
                            let approval =
                                { question with
                                    kind = QuestionKind.Approval
                                    text =
                                        "UNSANDBOXED SHELL — run as the host user?\nWorking directory: /reviewed\nCommand: pwd"
                                    options = [ QuestionSnapshot.denyAnswer; QuestionSnapshot.approveAnswer ]
                                }

                            do!
                                inspect 80 24 (initialWith approval) (fun terminal token current ->
                                    task {
                                        do!
                                            task {
                                                let! scope = terminal.WaitForPanelScope token
                                                return! terminal.TabToMetric(scope.key "reader-body", token)
                                            }

                                        Expect.isTrue
                                            (terminal.ScreenContains "UNSANDBOXED SHELL")
                                            "warning appears on opening the panel"

                                        Expect.isEmpty
                                            (current () |> snd |> answers)
                                            "opening does not authorize the command"

                                        do! terminal.TabToMetric("question:list", token)
                                        terminal.Push "2"

                                        let! received =
                                            TestWait.Until(
                                                (fun () -> current () |> snd |> answers |> List.isEmpty |> not),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue received "explicit choice sent"

                                        match current () |> snd |> answers |> List.exactlyOne with
                                        | Request.Answer(_, _, _, answer) ->
                                            Expect.equal
                                                answer
                                                QuestionSnapshot.approveAnswer
                                                "the approval digit selects Approve once"
                                        | _ -> failtest "Expected answer"
                                    })
                        }
                    testCaseTask "keyboard selects and submits choices at supported panel sizes"
                    <| fun () ->
                        task {
                            for columns, rows in [ 120, 40; 80, 24; 40, 12 ] do
                                do!
                                    inspect columns rows (initial ()) (fun terminal token current ->
                                        task {
                                            do! terminal.TabToMetric("question:list", token)

                                            Expect.isEmpty
                                                (current () |> snd |> answers)
                                                "focusing a choice does not submit it"

                                            terminal.Push "\u001b[B\r"

                                            let! awaited5 =
                                                Galatea.TestSupport.TestWait.Until(
                                                    (fun () -> current () |> snd |> answers |> List.isEmpty |> not),
                                                    TimeSpan.FromSeconds 3.
                                                )

                                            Expect.isTrue (awaited5) "Enter submits the selected choice"

                                            match current () |> snd |> answers |> List.exactlyOne with
                                            | Request.Answer(_, session, identity, text) ->
                                                return
                                                    Expect.equal
                                                        (session, identity, text)
                                                        ("session", question.id, "Full")
                                                        "Down selected the second choice"
                                            | _ -> return failtest "Expected a typed answer"
                                        })

                        }
                    testCaseTask "a digit on prompt choices starts a typed answer without changing the composer"
                    <| fun () ->
                        task {
                            let state = initial ()
                            let key = EditorKey.composer "main" false
                            let state, _ = act (ClientAction.SetEditor(key, TextEditor "message draft")) state

                            do!
                                inspect 80 24 state (fun terminal token current ->
                                    task {
                                        do! terminal.TabToMetric("question:list", token)
                                        terminal.Push "2"
                                        do! terminal.WaitForFocusedMetric("question:entry:answer:question-1", token)
                                        do! terminal.WaitForEditorCursor(1, token)

                                        Expect.isEmpty
                                            (current () |> snd |> answers)
                                            "digits cannot immediately submit choices"

                                        terminal.Push "nd choice\r"

                                        let! awaited6 =
                                            Galatea.TestSupport.TestWait.Until(
                                                (fun () -> current () |> snd |> answers |> List.isEmpty |> not),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue (awaited6) "Enter submits typed text"

                                        match current () |> snd |> answers |> List.exactlyOne with
                                        | Request.Answer(_, _, _, text) ->
                                            Expect.equal text "2nd choice" "free text is preserved"
                                        | _ -> failtest "Expected answer"

                                        return
                                            Expect.equal
                                                (fst (current ())).interaction.editors[key].Text
                                                "message draft"
                                                "ordinary composer is separate"
                                    })

                        }
                    testCaseTask "Down at the last option moves focus into the custom answer input"
                    <| fun () ->
                        task {
                            do!
                                inspect 80 24 (initial ()) (fun terminal token current ->
                                    task {
                                        do! terminal.TabToMetric("question:list", token)
                                        terminal.Push "\u001b[B\u001b[B"

                                        let! _ =
                                            terminal.WaitForFrame(
                                                "Your answer focused",
                                                (fun frame ->
                                                    frame.FocusedNode
                                                    |> Option.filter (fun node ->
                                                        node.MetricName.EndsWith(
                                                            "question:entry:answer:question-1",
                                                            StringComparison.Ordinal
                                                        ))),
                                                token
                                            )

                                        terminal.Push "Custom reply\r"

                                        let! sent =
                                            TestWait.Until(
                                                (fun () -> current () |> snd |> answers |> List.isEmpty |> not),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue sent "Enter submits the custom reply"

                                        match current () |> snd |> answers |> List.exactlyOne with
                                        | Request.Answer(_, _, _, text) ->
                                            return Expect.equal text "Custom reply" "typed reply submitted"
                                        | _ -> return failtest "Expected answer"
                                    })
                        }
                ]
        ]
