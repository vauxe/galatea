module Galatea.App.ClientPresentationFixture

open Galatea.Tui

/// Tests can seed complete snapshots directly instead of replaying a backend history.
let initialize _columns _lines (state: ClientSnapshot) =
    ClientPresentation.present (state.conversations |> Map.keys |> Set.ofSeq) None state

/// A fixture that directly replaces source values supplies those targets explicitly.
let refresh previous _columns _lines (state: ClientSnapshot) =
    ClientPresentation.present (state.conversations |> Map.keys |> Set.ofSeq) (Some previous) state

let prepareSources (state: ClientSnapshot) = state

/// Write a `tui.json` fixture; the client itself only reads this file.
let writePreferences path (preferences: ClientPreferences) : Result<unit, string> =
    let text =
        match preferences.avatar with
        | None -> "{}"
        | Some options ->
            System.Text.Json.JsonSerializer.Serialize {| avatar = Galatea.Avatar.AvatarOptions.toJson (Some options) |}

    System.IO.File.WriteAllText(path, text)
    Ok()
