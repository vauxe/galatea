namespace Galatea.Tui

open Galatea.Protocol

[<RequireQualifiedAccess>]
type StatusList =
    | Sessions
    | BlockedCalls

[<RequireQualifiedAccess>]
type StatusMsg =
    | Select of StatusList * string
    | VisitSession of string
    | VisitTask of session: string * task: string
    | OpenCall of CallRef
    | Copy of string
    | Reconnect
    | RefreshSessionMetadata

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
            | true, Some previous ->
                // Only the page boundary can split one Session's ordered tasks.
                let prepend (prior: HostSessionStatus) (remaining: HostSessionStatus list) =
                    match remaining with
                    | first :: rest when prior.session = first.session ->
                        { first with
                            tasks = prior.tasks @ first.tasks
                        }
                        :: rest
                    | _ -> prior :: remaining

                { status with
                    sessions = List.foldBack prepend previous.sessions status.sessions
                    sessions_dir_bytes = previous.sessions_dir_bytes
                }
            | _ -> status

        { state with snapshot = Some snapshot }

    let update message (state: StatusPanelState) =
        match message with
        | StatusMsg.Select(list, key) ->
            { state with
                selected = state.selected.Add(list, key)
            },
            PanelOutcome.Stay
        | StatusMsg.VisitSession session -> state, PanelOutcome.Route(HostIntent.VisitStatus session)
        | StatusMsg.VisitTask(session, call) -> state, PanelOutcome.Route(HostIntent.VisitTask(session, call))
        | StatusMsg.OpenCall call -> state, PanelOutcome.Route(HostIntent.OpenCall call)
        | StatusMsg.Copy text -> state, PanelOutcome.Route(HostIntent.Copy text)
        | StatusMsg.Reconnect -> state, PanelOutcome.Route HostIntent.Reconnect
        | StatusMsg.RefreshSessionMetadata -> state, PanelOutcome.Route HostIntent.RefreshSessionMetadata
