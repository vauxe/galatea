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

[<AutoOpen>]
module internal ElementExtensions =
    type Element with
        member this.FixedHeight(rows: int) = Ui.fixedHeight rows this
