namespace Galatea.Tui

open PanelControls

module internal HelpPanel =
    let view (frame: PanelRenderFrame) =
        let display = renderDisplay frame

        [ yield (display ReaderSlot.Help "" TerminalHelp.content)
          yield (renderMenuHint frame "↑↓ scroll · Esc close") ]
