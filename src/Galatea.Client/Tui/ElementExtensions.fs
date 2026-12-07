namespace Galatea.Tui

open Galatea.Terminal

module internal FocusTarget =
    let inRegion (region: FocusRegion) (target: FocusTarget) = target.Region = region.key

    let isRegionStart (region: FocusRegion) (target: FocusTarget) =
        target.Region = region.key
        && (region <> FocusRegion.Composer || target.IsEditor)

module internal Ui =
    let inRegion (region: FocusRegion) (element: Element) = Ui.region region.key element
    let composerKey (control: ComposerControl) (element: Element) = Ui.key control.key element

    /// A one-row input whose prompt uses the accent color.
    let lineInput (palette: TerminalPalette) prompt (editor: TextEditor) onChange =
        {
            Editor = editor
            OnChange = onChange
            Prompt = prompt
            PromptStyle = TerminalTheme.foreground palette.Accent
            ShowPlaceholderWhenFocused = false
            Placeholder = ""
            Wrap = false
            Multiline = false
            MinimumRows = 1
            MaximumRows = 1
        }

[<AutoOpen>]
module internal ElementExtensions =
    type Element with
        member this.FixedHeight(rows: int) = Ui.fixedHeight rows this
