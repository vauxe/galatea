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
        let list = renderList frame
        let query = renderQuery frame

        let search cursor =
            query (
                ClientState.queryHistory
                    { ConversationQuery.empty with
                        query = Some(ClientEditors.pageText (renderLivePage frame ()) PanelField.Query "" (current ()))
                        cursor = cursor }
            )

        rows.Add(renderPageEntryAccept frame "Find in conversation" PanelField.Query queryText (fun () -> search None))

        let page =
            panel.data
            |> Option.bind (function
                | ClientPanelData.History page -> Some page
                | _ -> None)

        if page |> Option.exists (fun page -> page.entries.IsEmpty && page.cursor.IsSome) then
            rows.Add(text "Search incomplete. Continue to search older history.")

        let entries = page |> Option.map _.entries |> Option.defaultValue []

        match page with
        | None ->
            rows.Add(
                renderMenuHint
                    frame
                    (if panel.request.IsSome then
                         "Searching conversation…"
                     else
                         "Type a keyword and press Enter to search · Esc back")
            )
        | Some _ when entries.IsEmpty ->
            rows.Add(mutedNote frame "No matching messages.")
            rows.Add(renderMenuHint frame "Enter search · Esc back")
        | Some _ ->
            rows.Add(
                list (
                    entries
                    |> List.map (fun result ->
                        let excerpt = Regex.Replace(defaultArg result.text "", @"\s+", " ").Trim()

                        let rowLabel =
                            if excerpt = "" then
                                safeDisplay result.label
                            else
                                safeDisplay result.label + " · " + safeDisplay excerpt

                        result.id,
                        rowLabel,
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

            rows.Add(renderMenuHint frame "Up/Down select · Enter jump to message · Esc back")
