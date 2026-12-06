namespace Galatea.Tui

open Galatea.Protocol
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
type HostIntent =
    | RenameSession of string
    | CloseSession
    | Leave of stopTasks: bool
    | VisitStatus of session: string
    | VisitTask of session: string * task: string
    | OpenCall of CallRef
    | Copy of string
    | Reconnect
    | ReadPanel of ReaderSlot * ReaderAction
    | RefreshSessionMetadata
    | Dismiss
    | CompactContext
    | BrowseTools
    | LoadRecordText of string * RecordField
    | CopyRecord of string * CopyContent
    | OpenLink of string
    | OpenDiagnostics
    | ToggleDetails of string
    | AddExcerpt of string
    | Notice of string
    | DismissNotice
    | RestoreRecovered of string
    | CopyRecovered of string
    | RetryPending of string
    | Rewind of string
    | ForkBefore of string * closePanel: bool
    | LoadOlder of string
    | SearchHistory of string option
    | RevealSearchHit of RecordId * entry: string
    | CopyAndDismiss of string
    | CopyRecordAndDismiss of string * CopyContent

[<RequireQualifiedAccess>]
[<NoComparison>]
type PanelOutcome =
    | Stay
    | Route of HostIntent
    | Focus of PanelFocusRequest
    | PathPicker of PathPickerCommand
    | ChoicePicker of ChoiceOutcome
    | Config of SettingsMsg
    | ConfigDetail of DetailAction
    | BackdropDim of BackdropDimMsg
    | ModelPicker of ModelPickerMsg
    | Profiles of DetailAction
    | Tools of ToolsMsg
