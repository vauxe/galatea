namespace Galatea.Tui

open Galatea.Terminal

[<RequireQualifiedAccess>]
[<NoEquality; NoComparison>]
type internal PanelHeader =
    | Title of title: string * summary: string
    | FilterBar of Element

[<NoEquality; NoComparison>]
type internal PanelPresentation =
    {
        surface: PanelSurface
        header: PanelHeader
        body: Element list
        pinnedActions: Element list
        readers: Map<ReaderKey, TranscriptState>
        hint: string
        bindShortcuts: Bindings -> unit
    }

[<NoEquality; NoComparison>]
type internal PanelRenderContext<'msg> =
    {
        scope: PanelKeyScope
        dispatch: 'msg -> unit
        palette: TerminalPalette
        width: int
        height: int
    }

[<RequireQualifiedAccess>]
[<NoComparison>]
type PanelOutcome =
    | Stay
    | Focus of PanelFocusRequest
    | PathPicker of PathPickerCommand
    | ChoicePicker of ChoiceOutcome
