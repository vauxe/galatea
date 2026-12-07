namespace Galatea.Tui

open Galatea.Protocol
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
