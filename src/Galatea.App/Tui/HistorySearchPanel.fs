namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal HistorySearchPanel =
    let view (frame: PanelRenderFrame) =
        let current = frame.actions.current

        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let queryText = ClientEditors.pageText panel PanelField.Query "" frame.state
        let button = renderButton frame
        let pageEntry = renderPageEntry frame
        let list = renderList frame
        let query = renderQuery frame

        let search cursor =
            query (
                ClientState.queryHistory
                    { ConversationQuery.empty with
                        query = Some(ClientEditors.pageText (renderLivePage frame ()) PanelField.Query "" (current ()))
                        cursor = cursor }
            )

        frame.enterAction <- (fun () -> search None)
        rows.Add(pageEntry "Find in conversation" PanelField.Query queryText)
        rows.Add(button "Search" (fun () -> search None))

        let page =
            panel.data
            |> Option.bind (function
                | ClientPanelData.History page -> Some page
                | _ -> None)

        if page |> Option.exists (fun page -> page.entries.IsEmpty && page.cursor.IsSome) then
            rows.Add(text "Search incomplete. Continue to search older history.")

        rows.Add(
            list (
                page
                |> Option.map _.entries
                |> Option.defaultValue []
                |> List.map (fun result ->
                    result.id,
                    result.label + " · " + defaultArg result.text "",
                    fun () ->
                        match result.record with
                        | Some record -> actions.revealResult (HistoryTarget.displayed record result.id)
                        | None ->
                            dispatch (
                                ClientAction.ValidationFailed(
                                    ClientOperation.History,
                                    "This search result has no retained record identity."
                                )
                            ))
            )
        )

        page
        |> Option.bind _.cursor
        |> Option.iter (fun cursor -> rows.Add(button "More results" (fun () -> search (Some cursor))))
