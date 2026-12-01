namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

/// A conversation page as the client displays it: items derived from the page's messages and tasks.
type HistoryPage =
    { snapshot: int64 option
      entries: ClientItem list
      cursor: string option }

[<RequireQualifiedAccess>]
type SearchMsg =
    | Edit of TextEditor
    | Select of string
    | Submit of cursor: string option
    | Reveal of RecordId * entry: string
    | Unavailable

type SearchState =
    { query: TextEditor
      page: HistoryPage option
      selected: string option }

module internal SearchState =
    let init () =
        { query = EmptyEditor.value
          page = None
          selected = None }

    let focusCandidates = [ "query"; "results"; "scroll" ]

    let update message (state: SearchState) =
        match message with
        | SearchMsg.Edit editor -> { state with query = editor }, PanelOutcome.Stay
        | SearchMsg.Select id -> { state with selected = Some id }, PanelOutcome.Stay
        | SearchMsg.Submit cursor -> state, PanelOutcome.Route(HostIntent.SearchHistory cursor)
        | SearchMsg.Reveal(record, entry) -> state, PanelOutcome.Route(HostIntent.RevealSearchHit(record, entry))
        | SearchMsg.Unavailable ->
            state, PanelOutcome.Route(HostIntent.Notice "The full message for this result is unavailable.")
