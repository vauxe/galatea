namespace Galatea.Tui

open System
open Galatea.Terminal

open PanelControls

module internal HelpPanel =
    let view (frame: PanelRenderFrame) =
        let rows = frame.rows
        let display = renderDisplay frame

        rows.Add(display ReaderSlot.Help "Keyboard and commands" TerminalHelp.content)
        rows.Add(renderMenuHint frame "Up/Down scroll · Esc back")
