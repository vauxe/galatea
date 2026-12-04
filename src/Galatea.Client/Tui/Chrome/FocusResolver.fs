namespace Galatea.Tui

open Galatea.Terminal

module internal FocusResolver =
    let key (candidate: PanelFocusRequest) = candidate.scope.key candidate.local

    let resolve (candidates: PanelFocusRequest list) (targets: FocusTarget list) =
        candidates
        |> List.tryPick (fun candidate ->
            let key = key candidate

            targets
            |> List.tryFind (fun target -> target.Region = FocusRegion.Panel.key && target.Key = key))
