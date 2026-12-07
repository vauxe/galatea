namespace Galatea.Tui

open Galatea.Protocol

module internal ContextPanelState =
    let focusCandidates = [ "scroll" ]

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
        match message with
        | ItemMsg.Select id -> { state with selected = Some id }
        | ItemMsg.SelectPart index ->
            { state with
                inspection =
                    { state.inspection with
                        selectedPartIndex = Some index
                    }
            }

module internal AlertsPanelState =
    let focusCandidates = [ "reader-summary"; "scroll" ]
