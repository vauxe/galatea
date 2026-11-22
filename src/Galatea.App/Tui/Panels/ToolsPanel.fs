namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal ToolsPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let listSelections = panel.listSelections

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame
        let listNamed = renderMenuList frame

        let snapshot = ClientState.selectedSession state
        let inspection = (ClientState.conversation state).capabilities
        let toolsField = PanelField.Session SettingField.Tools

        [ yield (renderInspectorTabs frame)

          match snapshot with
          | Some s ->
              let rawTools = String.concat ", " s.binding.tools
              let editable = s.state <> SessionRunState.Closed

              yield (renderSectionHeader frame "Session Tools")

              if editable then
                  let applyTools () =
                      dispatch ClientAction.SubmitToolsBinding

                  let toolsEditor =
                      ClientEditors.panelEditor frame.panel.owner toolsField rawTools state

                  yield
                      (renderEditorRowWith
                          frame
                          (Some applyTools)
                          toolsField
                          "Allowed tools"
                          "Comma-separated tool names (empty = none)…"
                          toolsEditor
                          (fun next -> change (PanelAction.SetField(toolsField, next))))
              else
                  yield
                      (renderKvGrid
                          frame
                          [ "Allowed tools",
                            (if s.binding.tools.IsEmpty then
                                 subdued "None"
                             else
                                 emphasized rawTools) ])
          | None when selectedMetadataMissing ->
              yield (mutedNote frame "Session tool binding is unavailable until Session details load.")
          | None -> ()

          let search = ClientEditors.pageText panel PanelField.CapabilityQuery ""

          let searchCapabilities () =
              dispatch ClientAction.SearchCapabilities

          yield (renderSectionHeader frame "Host Capabilities")
          yield (renderPageEntryAccept frame "Search capabilities" PanelField.CapabilityQuery "" searchCapabilities)

          match inspection with
          | None ->
              if snapshot.IsNone && not selectedMetadataMissing then
                  yield (mutedNote frame "Send a message to create a Session before inspecting or selecting its tools.")
              else
                  yield (mutedNote frame "Capability inspection has not loaded.")
          | Some capabilities when capabilities.sessionId = "" && capabilities.entries.IsEmpty ->
              yield
                  capabilities.notice
                  |> Option.defaultValue "Send a message to create a Session before inspecting or selecting its tools."
                  |> mutedNote frame
          | Some capabilities ->
              let freshness =
                  if state.connected then
                      "Inspection snapshot"
                  else
                      "Last known inspection (disconnected)"

              let inspectionTone =
                  match capabilities.status with
                  | CapabilityStatus.Failed -> PanelTone.Error
                  | CapabilityStatus.Unavailable -> PanelTone.Attention
                  | _ -> PanelTone.Accent

              yield
                  (renderKvGrid
                      frame
                      [ "Source", emphasized freshness
                        "Inspection", panelValue inspectionTone capabilities.status.label ])

              for notice in Option.toList capabilities.notice do
                  yield (mutedNote frame notice)

              let entries = capabilities.entries |> List.sortBy _.name

              if capabilities.status = CapabilityStatus.Ready && entries.IsEmpty then
                  yield (mutedNote frame "No capabilities match this search.")
              elif not entries.IsEmpty then
                  let canToggle =
                      snapshot |> Option.exists (fun s -> s.state <> SessionRunState.Closed)

                  yield
                      (listNamed
                          PanelListSlot.Capabilities
                          (entries
                           |> List.map (fun item ->
                               let selected = if item.selected then "✓ selected" else "not selected"

                               let toggle () =
                                   if canToggle then
                                       dispatch (ClientAction.ToggleTool item.name)

                               item.name, (item.name, emphasized selected), toggle)))

              let selectedName =
                  listSelections.TryFind
                      { panel = panel.name
                        slot = PanelListSlot.Capabilities }

              for item in
                  selectedName
                  |> Option.bind (fun name -> entries |> List.tryFind (fun item -> item.name = name))
                  |> Option.toList do
                  yield (renderSectionHeader frame ("Selected · " + item.name))

                  yield (renderKvGrid frame [ "Description", plain item.description; "Source", emphasized item.source ])

              for cursor in capabilities.cursor |> Option.toList do
                  yield
                      (button PanelButton.MoreCapabilities "More capabilities" (fun () ->
                          dispatch (ClientAction.RefreshCapabilities(capabilities.query, Some cursor))))

          yield
              (mutedNote
                  frame
                  "Allowed tools limit what this Session may call. Host capabilities list the tools this host provides.")

          if snapshot.IsSome then
              yield
                  (buttons
                      [ button PanelButton.RefreshCapabilities "Refresh" (fun () ->
                            renderDispatchMany
                                frame
                                [ ClientAction.Progress "Refreshing capabilities..."
                                  ClientAction.RefreshCapabilities(
                                      inspection |> Option.map _.query |> Option.defaultValue search,
                                      None
                                  ) ]) ])

          yield
              (renderMenuHint
                  frame
                  (if snapshot |> Option.exists (fun s -> s.state <> SessionRunState.Closed) then
                       "↑↓ row · Enter toggle/save · ←→ switch tab · Esc back"
                   else
                       "↑↓ row · ←→ switch tab · Esc back")) ]
