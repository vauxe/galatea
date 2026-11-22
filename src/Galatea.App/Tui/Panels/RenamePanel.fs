namespace Galatea.Tui

open System
open Galatea.Terminal

open PanelControls

module internal RenamePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let dispatch = renderDispatch frame
        let draft = renderDraftFor frame PanelField.SessionTitle
        let button = renderButton frame

        let renameSession () =
            dispatch (ClientAction.SubmitSessionTitle)

        [ yield
              (text (
                  "Current Session: "
                  + (ClientState.selectedSession state
                     |> Option.map SessionDisplay.snapshot
                     |> Option.defaultValue "New session")
              ))

          yield (renderEntryAccept frame "Title" PanelField.SessionTitle draft renameSession)
          yield (button PanelButton.Rename "Rename" renameSession) ]
