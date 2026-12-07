namespace Galatea.Tui

open Galatea.Protocol

[<RequireQualifiedAccess>]
type StatusList =
    | Sessions
    | BlockedCalls

[<RequireQualifiedAccess>]
type StatusMsg = Select of StatusList * string

type StatusPanelState =
    {
        snapshot: HostStatusSnapshot option
        selected: Map<StatusList, string>
    }

module internal StatusPanelState =
    let init =
        {
            snapshot = None
            selected = Map.empty
        }

    let surface = PanelSurface.Sheet

    let meta =
        { PanelMeta.standard with
            transcriptOverlay = TranscriptOverlay.Cover
        }

    let listKey =
        function
        | StatusList.Sessions -> "sessions"
        | StatusList.BlockedCalls -> "blocked-calls"

    let focusCandidates = [ "scroll" ]

    let accept append (status: HostStatusSnapshot) (state: StatusPanelState) =
        let snapshot =
            match append, state.snapshot with
            | true, Some previous -> HostStatusSnapshot.merge (previous, [ status ])
            | _ -> status

        { state with snapshot = Some snapshot }

    let update (StatusMsg.Select(list, key)) (state: StatusPanelState) =
        { state with
            selected = state.selected.Add(list, key)
        }
