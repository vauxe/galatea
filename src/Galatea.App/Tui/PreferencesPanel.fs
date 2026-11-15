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

module internal PreferencesPanel =
    let view (frame: PanelRenderFrame) =
        let current = frame.actions.current

        let state = frame.state
        let width = frame.width
        let capabilities = frame.capabilities
        let persistPreferences = frame.persistPreferences
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let button = renderButton frame

        let draft =
            state.interaction.preferencesDraft
            |> Option.defaultValue state.interaction.preferences

        let editPreferences change =
            let interaction = (current ()).interaction

            let latest =
                interaction.preferencesDraft |> Option.defaultValue interaction.preferences

            dispatch (ClientAction.EditPreferences(Some(change latest)))


        let capabilities = defaultArg capabilities TerminalCapabilities.Unknown

        let previewPalette = TerminalTheme.createForCapabilities draft capabilities

        let controls =
            [ renderSectionHeader frame "Interface & Accessibility"
              button "Back" (fun () -> dispatch ClientAction.ClosePanel)
              text (state.interaction.preferencesNotice |> Option.defaultValue "")
              renderToggleRow
                  frame
                  ("Color: " + if draft.colorEnabled then "Auto" else "Off")
                  draft.colorEnabled
                  (fun () ->
                      editPreferences (fun draft ->
                          { draft with
                              colorEnabled = not draft.colorEnabled }))
              renderToggleRow
                  frame
                  ("Symbols: " + if draft.simpleSymbols then "Simple" else "Unicode")
                  (not draft.simpleSymbols)
                  (fun () ->
                      editPreferences (fun draft ->
                          { draft with
                              simpleSymbols = not draft.simpleSymbols }))
              renderSectionHeader frame "Appearance"
              for appearance, label in
                  [ ClientAppearance.Auto, "Auto"
                    ClientAppearance.HighContrastDark, "High contrast dark"
                    ClientAppearance.HighContrastLight, "High contrast light" ] do
                  button
                      ("Appearance: "
                       + label
                       + if draft.appearance = appearance then " · selected" else "")
                      (fun () -> editPreferences (fun draft -> { draft with appearance = appearance }))
              renderSectionHeader frame "Preview — unapplied preferences"
              if not draft.colorEnabled then
                  Ui.text "Color Off: appearance colors are inactive; symbols and text remain visible."
              Ui.vertical
                  [ Ui.styled (TerminalTheme.foreground previewPalette.Foreground) "Reply text"
                    Ui.styled
                        (TerminalTheme.foreground previewPalette.Accent)
                        (if draft.simpleSymbols then "> Running" else "› Running")
                    Ui.styled (TerminalTheme.foreground previewPalette.Attention) "Waiting"
                    Ui.styled (TerminalTheme.foreground previewPalette.Error) "Failed"
                    Ui.styled
                        { Style.Default with
                            Foreground = previewPalette.SelectedText
                            Background = previewPalette.Selection
                            Attributes =
                                if draft.colorEnabled then
                                    TextAttributes.None
                                else
                                    TextAttributes.Reverse }
                        "Selected text"
                    Ui.spans
                        Clip
                        [ Ui.span "Horizon: " (TerminalTheme.foreground previewPalette.Muted)
                          :: ClientChrome.horizonSpans
                              previewPalette
                              (max 1 (width - 13))
                              0
                              false
                              { state with
                                  interaction =
                                      { state.interaction with
                                          preferences = draft } } ] ]
              |> Ui.paint
                  { Style.Default with
                      Background = previewPalette.Background }
              button "Apply preferences" (fun () ->
                  let latest = current ()

                  let value =
                      latest.interaction.preferencesDraft
                      |> Option.defaultValue latest.interaction.preferences

                  dispatch (ClientAction.ChangePreferences(value, defaultArg persistPreferences false)))
              button "Discard changes" (fun () -> dispatch (ClientAction.EditPreferences None))
              button "Restore defaults" (fun () -> editPreferences (fun _ -> ClientPreferences.defaults)) ]

        rows.AddRange controls
