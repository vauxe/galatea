namespace Galatea.Tui

open Galatea.Protocol

[<RequireQualifiedAccess>]
type ContextMsg =
    | Compact
    | BrowseTools

module internal ContextPanelState =
    let focusCandidates = [ "scroll" ]

    let update =
        function
        | ContextMsg.Compact -> PanelOutcome.Route HostIntent.CompactContext
        | ContextMsg.BrowseTools -> PanelOutcome.Route HostIntent.BrowseTools

type CallPanelState =
    {
        reference: CallRef
    }

    member this.callId = this.reference.label

module internal CallPanelState =
    let focusCandidates = [ "reader-call"; "scroll" ]

type ItemInspectionState =
    {
        itemId: string
        text: string
        fromSelection: bool
        codeBlock: string option
        selectedPartIndex: int option
    }

module ItemInspectionState =
    let empty =
        {
            itemId = ""
            text = ""
            fromSelection = false
            codeBlock = None
            selectedPartIndex = None
        }

[<RequireQualifiedAccess>]
type ItemMode =
    | Actions
    | Diagnostics

[<RequireQualifiedAccess>]
type ItemMsg =
    | Select of string
    | SelectPart of int
    | LoadText of string * RecordField
    | Copy of string
    | CopyRecord of string * CopyContent
    | InspectCall of string
    | OpenLink of string
    | Rewind of string
    | Fork of string
    | Details
    | ToggleDetails of string
    | AddExcerpt of string
    | Notice of string

type ItemPanelState =
    {
        mode: ItemMode
        inspection: ItemInspectionState
        selected: string option
    }

module internal ItemPanelState =
    let init mode inspection =
        {
            mode = mode
            inspection = inspection
            selected = None
        }

    let focusCandidates state =
        match state.mode with
        | ItemMode.Actions -> [ "actions"; "scroll" ]
        | ItemMode.Diagnostics ->
            [
                "inspect-call"
                "reader-diagnostics"
                "load-text"
                "copy-output"
                "copy-markdown"
                "copy-source"
                "reader-body"
                "parts"
                "links"
                "scroll"
            ]

    let update message (state: ItemPanelState) =
        let route intent = state, PanelOutcome.Route intent

        match message with
        | ItemMsg.Select id -> { state with selected = Some id }, PanelOutcome.Stay
        | ItemMsg.SelectPart index ->
            { state with
                inspection =
                    { state.inspection with
                        selectedPartIndex = Some index
                    }
            },
            PanelOutcome.Stay
        | ItemMsg.LoadText(id, field) -> route (HostIntent.LoadRecordText(id, field))
        | ItemMsg.Copy text -> route (HostIntent.CopyAndDismiss text)
        | ItemMsg.CopyRecord(id, content) ->
            match state.mode with
            | ItemMode.Actions -> route (HostIntent.CopyRecordAndDismiss(id, content))
            | ItemMode.Diagnostics -> route (HostIntent.CopyRecord(id, content))
        | ItemMsg.InspectCall id -> route (HostIntent.OpenCall(CallRef.Call id))
        | ItemMsg.OpenLink url -> route (HostIntent.OpenLink url)
        | ItemMsg.Rewind input -> route (HostIntent.Rewind input)
        | ItemMsg.Fork input -> route (HostIntent.ForkBefore(input, false))
        | ItemMsg.Details -> route HostIntent.OpenDiagnostics
        | ItemMsg.ToggleDetails id -> route (HostIntent.ToggleDetails id)
        | ItemMsg.AddExcerpt text -> route (HostIntent.AddExcerpt text)
        | ItemMsg.Notice text -> route (HostIntent.Notice text)

[<RequireQualifiedAccess>]
type AlertsMsg =
    | Hide
    | RestoreDraft of string
    | CopyDraft of string
    | Retry of string
    | Reconnect

module internal AlertsPanelState =
    let focusCandidates = [ "dismiss-notice"; "reader-summary"; "scroll" ]

    let update =
        function
        | AlertsMsg.Hide -> PanelOutcome.Route HostIntent.DismissNotice
        | AlertsMsg.RestoreDraft id -> PanelOutcome.Route(HostIntent.RestoreRecovered id)
        | AlertsMsg.CopyDraft id -> PanelOutcome.Route(HostIntent.CopyRecovered id)
        | AlertsMsg.Retry id -> PanelOutcome.Route(HostIntent.RetryPending id)
        | AlertsMsg.Reconnect -> PanelOutcome.Route HostIntent.Reconnect
