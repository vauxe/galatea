namespace Galatea.Tui

open System
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal HistorySearchPanel =
    let view (frame: PanelRenderFrame) (page: HistoryPage option) =
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let queryText = ClientEditors.pageText panel PanelField.Query ""
        let button = renderButton frame
        let list = renderList frame

        let search cursor =
            dispatch (ClientAction.SearchHistory cursor)

        [ yield (renderPageEntryAccept frame "Find in conversation" PanelField.Query queryText (fun () -> search None))

          if page |> Option.exists (fun page -> page.entries.IsEmpty && page.cursor.IsSome) then
              yield (text "Search incomplete. Continue to search older history.")

          let entries = page |> Option.map _.entries |> Option.defaultValue []

          match page with
          | None ->
              yield
                  (renderMenuHint
                      frame
                      (if panel.request.IsSome then
                           "Searching conversation…"
                       else
                           "Type a keyword and press Enter to search · Esc back"))
          | Some _ when entries.IsEmpty ->
              yield (mutedNote frame "No matching messages.")
              yield (renderMenuHint frame "Enter search · Esc back")
          | Some _ ->
              yield
                  (list (
                      entries
                      |> List.map (fun result ->
                          let excerpt = Regex.Replace(result.text, @"\s+", " ").Trim()

                          let rowLabel =
                              if excerpt = "" then
                                  safeDisplay result.label
                              else
                                  safeDisplay result.label + " · " + safeDisplay excerpt

                          result.id,
                          rowLabel,
                          fun () ->
                              match result.record with
                              | Some record ->
                                  dispatch (ClientAction.RevealSearchResult(HistoryTarget.displayed record result.id))
                              | None ->
                                  dispatch (ClientAction.Notice "This search result has no retained record identity."))
                  ))

              for cursor in page |> Option.bind _.cursor |> Option.toList do
                  yield (button PanelButton.MoreResults "More results" (fun () -> search (Some cursor)))

              yield (renderMenuHint frame "Up/Down select · Enter jump to message · Esc back") ]
