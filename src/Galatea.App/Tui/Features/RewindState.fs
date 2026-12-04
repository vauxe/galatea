namespace Galatea.Tui

[<RequireQualifiedAccess>]
type RewindMsg =
    | Select of string
    | Confirm of string
    | Fork of string
    | Older of string

type RewindState =
    {
        originScroll: TranscriptScrollState option
        selectedPrompt: string option
        targetItemId: string option
    }

module internal RewindState =
    let init =
        {
            originScroll = None
            selectedPrompt = None
            targetItemId = None
        }

    let surface = PanelSurface.Dock None
    let focusCandidates = [ "prompts"; "scroll" ]

    let meta state =
        { PanelMeta.standard with
            transcriptOverlay =
                state.targetItemId
                |> Option.map TranscriptOverlay.GhostAfter
                |> Option.defaultValue TranscriptOverlay.Preserve
        }

    let resolve (candidates: (string * 'a) list) state =
        candidates
        |> List.tryFind (fun (input, _) -> Some input = state.selectedPrompt)
        |> Option.orElseWith (fun () -> List.tryLast candidates)

    let update message state =
        match message with
        | RewindMsg.Select input ->
            { state with
                selectedPrompt = Some input
            },
            PanelOutcome.Stay
        | RewindMsg.Confirm input -> state, PanelOutcome.Route(HostIntent.Rewind input)
        | RewindMsg.Fork input -> state, PanelOutcome.Route(HostIntent.ForkBefore(input, true))
        | RewindMsg.Older cursor -> state, PanelOutcome.Route(HostIntent.LoadOlder cursor)
