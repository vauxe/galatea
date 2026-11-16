namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal HelpPanel =
    let view (frame: PanelRenderFrame) =
        let rows = frame.rows
        let display = renderDisplay frame

        rows.Add(display ReaderSlot.Help "Keyboard and commands" TerminalHelp.content)
        rows.Add(renderMenuHint frame "Up/Down scroll · Esc back")
