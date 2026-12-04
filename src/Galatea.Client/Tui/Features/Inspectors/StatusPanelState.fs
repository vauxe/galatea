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
    | VisitTask of session: string * call: string
    | OpenCall of string
    | Copy of string
    | Reconnect
    | RefreshSessionMetadata

type StatusPanelState =
    {
        snapshot: HostStatusSnapshot option
        request: string option
        selected: Map<StatusList, string>
    }

module internal StatusPanelState =
    let init =
        {
            snapshot = None
            request = None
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

    let private hasSessions (state: StatusPanelState) =
        state.snapshot |> Option.exists (fun status -> not status.sessions.IsEmpty)

    let focusCandidates state =
        [
            if hasSessions state then
                yield listKey StatusList.Sessions
            yield "scroll"
        ]

    let accept (scope: PanelKeyScope) focused status (state: StatusPanelState) =
        let next =
            { state with
                snapshot = Some status
                request = None
            }

        let outcome =
            if hasSessions next && focused = Some(scope.key "scroll") then
                PanelOutcome.Focus
                    {
                        scope = scope
                        local = listKey StatusList.Sessions
                    }
            else
                PanelOutcome.Stay

        next, outcome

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
