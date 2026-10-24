module Galatea.App.ClientRequestStateTests

open Expecto
open Galatea.Protocol
open Galatea.Tui

let private apply action state =
    ClientState.update (ClientEvent.Act action) state

let private requests effects =
    effects
    |> List.choose (function
        | ClientEffect.Send request -> Some request
        | _ -> None)

let tests =
    testList
        "client request allocation"
        [ testList
              "unit"
              [ testCase "mismatched responses preserve requests, feedback, and navigation"
                <| fun () ->
                    let initial = ClientState.create "/project" "draft"

                    let waiting, effects =
                        apply
                            (ClientState.query (RequestOperation.Workspace WorkspaceOperation.List) "list" [] initial)
                            initial

                    let id = requests effects |> List.exactlyOne |> Request.id

                    let data =
                        ClientJson.objectValue [ "items", System.Text.Json.JsonSerializer.SerializeToElement [||] ]

                    for notification in
                        [ Notification.Capabilities(id, QueryResponseFixtures.capabilities "s")
                          Notification.Accepted(id, "unexpected-session", "unexpected-input", 1L)
                          WorkspaceResponseFixtures.forRequest ("another-id") None (data) ] do
                        for update in [ ClientState.update; ClientTransition.update 100 30 ] do
                            let after, effects = update (ClientEvent.Received notification) waiting
                            Expect.isTrue (after.pending.ContainsKey id) "request remains pending"
                            Expect.equal after.feedback waiting.feedback "feedback is unchanged"
                            Expect.equal after.interaction.terminal waiting.interaction.terminal "focus is unchanged"
                            Expect.isEmpty effects "no effects follow a mismatched response"

                    let completed, _ =
                        ClientState.update
                            (ClientEvent.Received(WorkspaceResponseFixtures.forRequest (id) None (data)))
                            waiting

                    Expect.isFalse (completed.pending.ContainsKey id) "matching response completes the request"

                    let failed, _ =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some id
                                      session = None
                                      text = "refused" }
                            ))
                            waiting

                    Expect.isFalse (failed.pending.ContainsKey id) "matching problem completes the request"

                testCase "replaying a transition emits identical request IDs and bodies"
                <| fun _ ->
                    let state = ClientState.create "/project" "draft"
                    let action = ClientAction.OpenPanel "sessions"
                    let first, firstEffects = apply action state
                    let second, secondEffects = apply action state
                    Expect.equal first.requestSequence second.requestSequence "allocation is a state transition"

                    let signature effects =
                        requests effects
                        |> List.map (fun request ->
                            match request with
                            | Request.Sessions(id, _) -> id, ClientProtocol.encode request
                            | _ -> failtest "Expected session query")

                    Expect.equal (signature firstEffects) (signature secondEffects) "wire request can be replayed"
                    Expect.equal state.requestSequence 0L "input state unchanged"
                testCase "sequential identical queries remain distinct and keep pending ownership"
                <| fun _ ->
                    let initial = ClientState.create "/project" "first"

                    let action =
                        ClientState.query (RequestOperation.Workspace WorkspaceOperation.List) "list" [] initial

                    let first, a = apply action initial
                    let second, b = apply action first
                    let firstId = requests a |> List.exactlyOne |> Request.id
                    let secondId = requests b |> List.exactlyOne |> Request.id
                    Expect.notEqual firstId secondId "each send gets a new identity"
                    Expect.equal second.pending.Count 2 "both responses can be matched"
                    Expect.equal second.pending[firstId].target "first" "first request remains owned"
                testCase "empty draft identifiers are replayable and unique across transitions"
                <| fun _ ->
                    let initial = ClientState.create "/project" "first"
                    let first, _ = apply (ClientAction.NewSession "") initial
                    let replay, _ = apply (ClientAction.NewSession "") initial
                    let next, _ = apply (ClientAction.NewSession "") first
                    Expect.equal first.selected replay.selected "same input gives same draft"
                    Expect.notEqual first.selected next.selected "later draft has another identity"
                testCase "independent client namespaces do not collide"
                <| fun _ ->
                    let run () =
                        ClientState.create "/project" "draft"
                        |> apply (ClientAction.OpenPanel "sessions")
                        |> snd
                        |> requests
                        |> List.exactlyOne
                        |> Request.id

                    Expect.notEqual (run ()) (run ()) "initialization creates the client namespace" ] ]
