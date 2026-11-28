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

type PanelActions =
    { dispatch: ClientAction -> unit
      palette: TerminalPalette }

let renderPanels (actions: PanelActions) (state: ClientSnapshot) width height =
    let mutable prepared = Map.empty

    TerminalPanels.render
        actions.dispatch
        actions.palette
        None
        state
        state.panel.Value
        width
        height
        (fun key ->
            prepared.TryFind key
            |> Option.defaultWith (fun () -> state.interaction.reader key))
        (fun key reader -> prepared <- prepared.Add(key, reader))
