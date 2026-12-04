module Galatea.App.ClientRequestStateTests

open Expecto
open Galatea.Protocol
open Galatea.Tui

let private apply action state =
    (ClientTransition.update 0L) (ClientEvent.Act action) state

let private requests effects =
    effects
    |> List.choose (function
        | ClientEffect.Send request ->
            Expect.equal
                (request |> ClientProtocol.encode |> Protocol.decode 65536)
                (Ok request)
                "emitted request satisfies the wire contract"

            Some request
        | _ -> None)

let private historyQuery =
    ClientState.queryHistoryRequest
        {
            session = "s"
            view = HistoryReadView.Conversation ConversationQuery.empty
        }

let private historyReply id =
    HistoryResponseFixtures.notification
        "s"
        (id, JsonFixture.objectValue [ "entries", TestJson.element ([||]: obj array) ])

let tests =
    testList
        "client request allocation"
        [
            testList
                "unit"
                [
                    testCase "foreign receipts are ignored and owned mismatches complete with a protocol error"
                    <| fun () ->
                        let initial = ClientState.create (TestPaths.absolutePath "/project") "draft"

                        let waiting, effects = historyQuery initial

                        let id = requests effects |> List.exactlyOne |> Request.id

                        for notification in
                            [
                                ServerFrame.Reply(HostReply.Capabilities(id, QueryResponseFixtures.capabilities "s"))
                                ServerFrame.Reply(
                                    HostReply.Accepted(
                                        AdmissionKind.Message,
                                        id,
                                        "unexpected-session",
                                        "unexpected-input",
                                        1L
                                    )
                                )
                                historyReply "another-id"
                            ] do
                            let after, effects =
                                ClientTransition.update 0L (ClientEvent.Received notification) waiting

                            if Response.requestId notification = Some id then
                                Expect.isFalse (after.pending.ContainsKey id) "protocol error ends the wait"

                                Expect.isTrue
                                    (after.feedback.conditions
                                     |> Map.exists (fun _ condition -> condition.text = Response.mismatch))
                                    "protocol error is reported"
                            else
                                Expect.isTrue (after.pending.ContainsKey id) "foreign ID cannot end the wait"
                                Expect.equal after.feedback waiting.feedback "feedback is unchanged"

                            Expect.equal after.interaction.terminal waiting.interaction.terminal "focus is unchanged"
                            Expect.isEmpty effects "no effects follow a mismatched response"

                        let completed, _ =
                            (ClientTransition.update 0L) (ClientEvent.Received(historyReply id)) waiting

                        Expect.isFalse (completed.pending.ContainsKey id) "matching response completes the request"

                        let failed, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request id
                                            code = ProblemCode.Refused
                                            text = "refused"
                                        }
                                ))
                                waiting

                        Expect.isFalse (failed.pending.ContainsKey id) "matching problem completes the request"
                    testCase "replaying a transition emits identical request IDs and bodies"
                    <| fun _ ->
                        let state = ClientState.create (TestPaths.absolutePath "/project") "draft"
                        let action = ClientAction.OpenPanel PanelKind.Hub
                        let first, firstEffects = apply action state
                        let second, secondEffects = apply action state
                        Expect.equal first.requestSequence second.requestSequence "allocation is a state transition"

                        let signature effects =
                            requests effects
                            |> List.map (fun request -> Request.id request, ClientProtocol.encode request)

                        Expect.equal (signature firstEffects) (signature secondEffects) "wire request can be replayed"
                        Expect.equal state.requestSequence 0L "input state unchanged"
                    testCase "sequential identical queries remain distinct and keep pending ownership"
                    <| fun _ ->
                        let initial = ClientState.create (TestPaths.absolutePath "/project") "first"

                        let first, a = historyQuery initial
                        let second, b = historyQuery first
                        let firstId = requests a |> List.exactlyOne |> Request.id
                        let secondId = requests b |> List.exactlyOne |> Request.id
                        Expect.notEqual firstId secondId "each send gets a new identity"
                        Expect.equal second.pending.Count 2 "both responses can be matched"
                        Expect.equal second.pending[firstId].target "first" "first request remains owned"
                    testCase "empty draft identifiers are replayable and unique across transitions"
                    <| fun _ ->
                        let initial = ClientState.create (TestPaths.absolutePath "/project") "first"
                        let first, _ = apply (ClientAction.NewSession "") initial
                        let replay, _ = apply (ClientAction.NewSession "") initial
                        let next, _ = apply (ClientAction.NewSession "") first
                        Expect.equal first.selected replay.selected "same input gives same draft"
                        Expect.notEqual first.selected next.selected "later draft has another identity"
                    testCase "independent client namespaces do not collide"
                    <| fun _ ->
                        let run () =
                            ClientState.create (TestPaths.absolutePath "/project") "draft"
                            |> apply (ClientAction.OpenPanel PanelKind.Hub)
                            |> snd
                            |> requests
                            |> List.pick (function
                                | Request.Sessions(id, _) -> Some id
                                | _ -> None)

                        Expect.notEqual (run ()) (run ()) "initialization creates the client namespace"
                ]
        ]
