module internal Galatea.App.ClientTransitionFixture

// Pure client transitions at time 0. `update`, `act`, and `receive` return the
// state with its effects; `handle`, `apply`, and `note` return only the state.

open Galatea.Tui

let update event state = ClientTransition.update 0L event state

let handle event state = update event state |> fst

let act action state = update (ClientEvent.Act action) state

let apply action state = act action state |> fst

let receive frame state =
    update (ClientEvent.Received frame) state

let note frame state = receive frame state |> fst
