module Galatea.App.ClientPresentationFixture

open Galatea.Tui

/// Tests can seed complete snapshots directly instead of replaying a backend history.
let initialize _columns _lines (state: ClientSnapshot) =
    ClientPresentation.present (state.conversations |> Map.keys |> Set.ofSeq) None state

/// A fixture that directly replaces source values supplies those targets explicitly.
let refresh previous _columns _lines (state: ClientSnapshot) =
    ClientPresentation.present (state.conversations |> Map.keys |> Set.ofSeq) (Some previous) state

let prepareSources (state: ClientSnapshot) = state

/// Replace `tui.json` through the client's own writer.
let savePreferences path preferences =
    (ClientPreferences.updateAsync path (fun _ -> preferences)).GetAwaiter().GetResult()
    |> Result.map ignore

let updatePreferences path edit =
    (ClientPreferences.updateAsync path edit).GetAwaiter().GetResult()

/// Write a `tui.json` fixture; the client itself only reads this file.
let writePreferences path (preferences: ClientPreferences) : Result<unit, string> =
    let text =
        match preferences.avatar with
        | None -> "{}"
        | Some options ->
            TestJson.text (TestJson.objectValue [ "avatar", box (Galatea.Avatar.AvatarOptions.toJson (Some options)) ])

    System.IO.File.WriteAllText(path, text)
    Ok()

[<NoEquality; NoComparison>]
type PanelActions =
    {
        dispatch: ClientAction -> unit
        palette: TerminalPalette
    }

let internal renderView inputs state =
    (TerminalClientView.prepare inputs state).element

let internal renderPanel dispatch palette terminalLink state panel width height =
    (PanelView.prepare dispatch palette terminalLink state panel width height).element

let renderPanels (actions: PanelActions) (state: ClientSnapshot) width height =
    renderPanel actions.dispatch actions.palette None state state.panel.Value width height

let internal preparePanels (actions: PanelActions) (state: ClientSnapshot) width height =
    PanelView.prepare actions.dispatch actions.palette None state state.panel.Value width height
