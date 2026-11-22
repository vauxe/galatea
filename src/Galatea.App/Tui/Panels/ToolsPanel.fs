namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

open PanelControls

module internal ToolsPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let session = ClientState.selectedSession state
        let capabilities = (ClientState.conversation state).capabilities
        let query = (ClientEditors.pageText panel PanelField.CapabilityQuery "").Trim()

        let entries =
            capabilities
            |> Option.map (fun view ->
                view.entries
                |> List.filter (fun item -> item.name.Contains(query, StringComparison.OrdinalIgnoreCase)))
            |> Option.defaultValue []

        let selected =
            let key =
                { panel = panel.name
                  slot = PanelListSlot.Capabilities }

            let name = panel.listSelections.TryFind key

            entries
            |> List.tryFind (fun item -> Some item.name = name)
            |> Option.orElseWith (fun () -> List.tryHead entries)

        let allowed =
            session
            |> Option.map (fun session -> Set.ofList (ClientState.allowedTools session state))
            |> Option.defaultValue Set.empty

        let canToggle =
            state.connected
            && (session
                |> Option.exists (fun session -> session.state <> SessionRunState.Closed && session.owner_host.IsNone))
            && (capabilities
                |> Option.exists (fun view ->
                    view.status = CapabilityStatus.Ready || view.status = CapabilityStatus.Loading))

        let refresh () =
            dispatch ClientAction.SearchCapabilities

        [ yield renderPageEntryAccept frame "Search tools…" PanelField.CapabilityQuery "" refresh

          if entries.IsEmpty then
              let notice =
                  match capabilities with
                  | Some { notice = Some text } -> text
                  | Some { status = CapabilityStatus.Ready } -> "No tools match this search."
                  | _ -> "Loading tools…"

              yield renderMenuHint frame notice
          else
              yield
                  entries
                  |> List.map (fun item ->
                      let marker = if allowed.Contains item.name then "[✓] " else "[ ] "

                      item.name,
                      marker + item.name,
                      fun () ->
                          if canToggle then
                              dispatch (ClientAction.ToggleTool item.name))
                  |> renderListNamed frame PanelListSlot.Capabilities
                  |> Ui.bind (fun bindings ->
                      bindings.TryFind(KeyPress.Of Key.Enter)
                      |> Option.iter (TerminalKeys.bindPress bindings (KeyPress.Of Key.Space)))

              for item in Option.toList selected do
                  yield renderMenuHint frame item.description

              for view in Option.toList capabilities do
                  for notice in Option.toList view.notice do
                      yield renderMenuHint frame notice

          if session.IsSome && state.connected then
              yield
                  buttons
                      [ renderButton frame PanelButton.RefreshCapabilities "Refresh" refresh
                        for view in Option.toList capabilities do
                            if view.query = query && view.status = CapabilityStatus.Ready then
                                for cursor in Option.toList view.cursor do
                                    renderButton frame PanelButton.MoreCapabilities "More capabilities" (fun () ->
                                        dispatch (ClientAction.RefreshCapabilities(query, Some cursor))) ]

          let hint =
              if canToggle then
                  "↑↓ tool · Enter/Space toggle · Enter in search to query host · Esc back"
              else
                  "Enter in search to query host · Esc back"

          yield renderMenuHint frame hint ]
