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

/// Fluent sizing for elements, matching how views compose rows.
[<AutoOpen>]
module internal ElementExtensions =
    type Element with
        member this.FixedHeight(rows: int) = Ui.fixedHeight rows this
        member this.FixedWidth(columns: int) = Ui.fixedWidth columns this
        member this.FillHeight() = Ui.fillHeight this
        member this.FillWidth() = Ui.fillWidth this
        member this.Fill() = Ui.fill this
        member this.Bind(configure: Bindings -> unit) = Ui.bind configure this
