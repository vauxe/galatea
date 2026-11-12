module Galatea.App.ClientPresentationFixture

open Galatea.Tui

/// Tests can seed complete snapshots directly instead of replaying a backend history.
let initialize preferences columns lines (state: ClientSnapshot) =
    let state =
        { state with
            interaction =
                { state.interaction with
                    preferences = preferences } }

    ClientPresentation.present (state.conversations |> Map.keys |> Set.ofSeq) None columns lines state

/// A fixture that directly replaces source values supplies those targets explicitly.
let refresh previous columns lines (state: ClientSnapshot) =
    ClientPresentation.present (state.conversations |> Map.keys |> Set.ofSeq) (Some previous) columns lines state

let prepareSources (state: ClientSnapshot) =
    (state, state.conversations |> Map.keys)
    ||> Seq.fold (fun current target -> TerminalPanelState.presentReader target current)
