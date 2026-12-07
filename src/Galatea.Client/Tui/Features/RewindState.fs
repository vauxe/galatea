namespace Galatea.Tui

[<RequireQualifiedAccess>]
type RewindMsg = Select of string

type RewindState =
    {
        originScroll: TranscriptScrollState option
        selectedPrompt: string option
        targetItemId: string option
        pagesRemaining: int
    }

module internal RewindState =
    let init =
        {
            originScroll = None
            selectedPrompt = None
            targetItemId = None
            pagesRemaining = 32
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

    let update (RewindMsg.Select input) state =
        { state with
            selectedPrompt = Some input
        }
