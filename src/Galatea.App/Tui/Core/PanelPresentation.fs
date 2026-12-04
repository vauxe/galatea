namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type internal PanelHeader =
    | Title of title: string * summary: string
    | FilterBar of Element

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

type internal PanelRenderContext<'msg> =
    {
        scope: PanelKeyScope
        dispatch: 'msg -> unit
        palette: TerminalPalette
        width: int
        height: int
    }

[<RequireQualifiedAccess>]
type HostIntent =
    | RenameSession of string
    | CloseSession
    | Leave of stopTasks: bool
    | VisitStatus of session: string
    | VisitTask of session: string * call: string
    | OpenCall of string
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
