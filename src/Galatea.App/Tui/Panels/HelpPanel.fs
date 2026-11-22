namespace Galatea.Tui

open System
open Galatea.Terminal

open PanelControls

module internal HelpPanel =
    let view (frame: PanelRenderFrame) =
        let display = renderDisplay frame

        [ yield (display ReaderSlot.Help "Keyboard and commands" TerminalHelp.content)
          yield (renderMenuHint frame "Up/Down scroll · Esc back") ]
