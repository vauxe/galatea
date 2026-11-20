module Galatea.App.ClientPresentationFixture

open Galatea.Tui

/// Tests can seed complete snapshots directly instead of replaying a backend history.
let initialize columns lines (state: ClientSnapshot) =
    ClientPresentation.present (state.conversations |> Map.keys |> Set.ofSeq) None columns lines state

/// A fixture that directly replaces source values supplies those targets explicitly.
let refresh previous columns lines (state: ClientSnapshot) =
    ClientPresentation.present (state.conversations |> Map.keys |> Set.ofSeq) (Some previous) columns lines state

let prepareSources (state: ClientSnapshot) =
    (state, state.conversations |> Map.keys)
    ||> Seq.fold (fun current target -> TerminalPanelState.presentReader target current)

/// Write a `tui.json` fixture; the client itself only reads this file.
let writePreferences path (preferences: ClientPreferences) : Result<unit, string> =
    let text =
        match preferences.avatar with
        | None -> "{}"
        | Some options ->
            System.Text.Json.JsonSerializer.Serialize {| avatar = Galatea.Avatar.AvatarOptions.toJson (Some options) |}

    System.IO.File.WriteAllText(path, text)
    Ok()
