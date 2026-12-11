namespace Galatea.Tui

open Galatea.Terminal

/// A conversation page as the client displays it: items derived from the page's messages and tasks.
[<NoComparison>]
type HistoryPage =
    {
        snapshot: int64 option
        entries: ClientItem list
        cursor: string option
    }

[<RequireQualifiedAccess>]
[<NoComparison>]
type SearchMsg =
    | Edit of TextEditor
    | Select of string

[<NoComparison>]
type SearchState =
    {
        submittedQuery: string
        query: TextEditor
        page: HistoryPage option
        selected: string option
    }

module internal SearchState =
    let init () =
        {
            submittedQuery = ""
            query = EmptyEditor.value
            page = None
            selected = None
        }

    let moreCursor loading state =
        if loading || state.query.Text.Trim() <> state.submittedQuery then
            None
        else
            state.page |> Option.bind _.cursor

    let focusCandidates = [ "query"; "results"; "scroll" ]

    let update message (state: SearchState) =
        match message with
        | SearchMsg.Edit editor -> { state with query = editor }
        | SearchMsg.Select id -> { state with selected = Some id }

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
