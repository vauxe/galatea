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
              [ testCase "replaying a transition emits identical request IDs and bodies"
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
                    let action = ClientState.query "workspace" "list" [] initial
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
