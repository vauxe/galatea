namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal ToolsPanel =
    let view (frame: PanelRenderFrame) =
        let currentState = frame.actions.current
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let control = renderControl frame
        let listSelections = panel.view.listSelections
        let draftFor = renderDraftFor frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame
        let listNamed = renderListNamed frame

        let snapshot = ClientState.selectedSession state
        let inspection = state.capabilities.TryFind state.selected
        let toolsField = PanelField.Session SettingField.Tools

        rows.Add(renderInspectorTabs frame)

        match snapshot with
        | Some s ->
            let rawTools = String.concat ", " s.binding.tools
            let editable = s.state <> SessionRunState.Closed

            rows.Add(renderSectionHeader frame "Session Tools")

            if editable then
                let applyTools () =
                    let rawVal =
                        ClientEditors.panelText frame.actions.target toolsField rawTools (currentState ())

                    let values =
                        rawVal.Split([| '\n'; ',' |], StringSplitOptions.RemoveEmptyEntries)
                        |> Array.map _.Trim()
                        |> Array.filter ((<>) "")
                        |> Array.toList
                        |> Some

                    control (fun session ->
                        ControlRequest.Bind(
                            session,
                            { BindingRequest.empty with
                                tools = values }
                        ))

                let toolsEditor =
                    ClientEditors.panelEditor frame.actions.target toolsField rawTools state

                rows.Add(
                    renderEditorRowWith
                        frame
                        (Some applyTools)
                        "tools"
                        "Allowed tools"
                        "Comma-separated tool names (empty = none)…"
                        toolsEditor
                        (fun next -> change (PanelAction.SetField(toolsField, next)))
                )
            else
                rows.Add(renderKvGrid frame [ "Allowed tools", (if s.binding.tools.IsEmpty then "None" else rawTools) ])
        | None when selectedMetadataMissing ->
            rows.Add(mutedNote frame "Session tool binding is unavailable until Session details load.")
        | None -> ()

        let search = draftFor PanelField.CapabilityQuery

        let searchCapabilities () =
            dispatch (ClientAction.RefreshCapabilities(draftFor PanelField.CapabilityQuery, None))

        rows.Add(renderSectionHeader frame "Host Capabilities")
        rows.Add(renderEntryAccept frame "Search capabilities" PanelField.CapabilityQuery search searchCapabilities)

        match inspection with
        | None ->
            if snapshot.IsNone && not selectedMetadataMissing then
                rows.Add(mutedNote frame "Send a message to create a Session before inspecting or selecting its tools.")
            else
                rows.Add(mutedNote frame "Capability inspection has not loaded.")
        | Some capabilities when capabilities.sessionId = "" && capabilities.entries.IsEmpty ->
            capabilities.notice
            |> Option.defaultValue "Send a message to create a Session before inspecting or selecting its tools."
            |> mutedNote frame
            |> rows.Add
        | Some capabilities ->
            let freshness =
                if state.connected then
                    "Inspection snapshot"
                else
                    "Last known inspection (disconnected)"

            rows.Add(renderKvGrid frame [ "Source", freshness; "Inspection", capabilities.status.label ])

            capabilities.notice |> Option.iter (mutedNote frame >> rows.Add)

            let entries = capabilities.entries |> List.sortBy (fun item -> item.kind, item.name)

            if capabilities.status = CapabilityStatus.Ready && entries.IsEmpty then
                rows.Add(mutedNote frame "No capabilities match this search.")
            elif not entries.IsEmpty then
                let canToggle =
                    snapshot |> Option.exists (fun s -> s.state <> SessionRunState.Closed)

                let label (entry: CapabilityEntry) =
                    let selected =
                        match entry.selected with
                        | Some true -> "✓ selected"
                        | Some false -> "not selected"
                        | None -> "selection unavailable"

                    let avail =
                        match entry.available with
                        | Some true -> "available"
                        | Some false -> "unavailable"
                        | None -> entry.activation |> Option.map _.key |> Option.defaultValue "state unavailable"

                    formatMenuRow frame.width entry.name (selected + " · " + avail)

                let toggleEntry (entry: CapabilityEntry) () =
                    match entry.kind, entry.contract_key with
                    | CapabilityKind.Tool, Some toolKey when canToggle && toolKey <> "" ->
                        let latest = currentState ()

                        let curTools =
                            ClientState.selectedSession latest
                            |> Option.map _.binding.tools
                            |> Option.defaultValue []

                        let nextTools =
                            if List.contains toolKey curTools then
                                curTools |> List.filter ((<>) toolKey)
                            else
                                curTools @ [ toolKey ]

                        change (PanelAction.SetFieldText(toolsField, String.concat ", " nextTools))

                        control (fun session ->
                            ControlRequest.Bind(
                                session,
                                { BindingRequest.empty with
                                    tools = Some nextTools }
                            ))
                    | _ -> ()

                rows.Add(
                    listNamed
                        PanelListSlot.Capabilities
                        (entries |> List.map (fun item -> item.id, label item, toggleEntry item))
                )

            let selectedId =
                listSelections.TryFind
                    { panel = panel.name
                      slot = PanelListSlot.Capabilities }

            selectedId
            |> Option.bind (fun id -> entries |> List.tryFind (fun item -> item.id = id))
            |> Option.iter (fun item ->
                let optional =
                    Option.filter (String.IsNullOrWhiteSpace >> not)
                    >> Option.defaultValue "Unavailable"

                rows.Add(renderSectionHeader frame ("Selected · " + item.name))

                rows.Add(
                    renderKvGrid
                        frame
                        [ "Description", optional (Some item.description)
                          "Source", optional item.source
                          "Contract key", optional item.contract_key
                          "Activation", optional (item.activation |> Option.map _.key)
                          "Reason", optional item.reason
                          if item.shortened then
                              "Notice", "Description shortened by the backend." ]
                ))

            capabilities.cursor
            |> Option.iter (fun cursor ->
                rows.Add(
                    button "More capabilities" (fun () ->
                        dispatch (ClientAction.RefreshCapabilities(capabilities.query, Some cursor)))
                ))

        rows.Add(
            mutedNote
                frame
                "Allowed tools limit what this Session may call; host capabilities list installed tools, skills, and MCP servers."
        )

        if snapshot.IsSome then
            rows.Add(
                buttons
                    [ button "Refresh" (fun () ->
                          dispatch (ClientAction.Progress "Refreshing capabilities...")

                          dispatch (
                              ClientAction.RefreshCapabilities(
                                  inspection |> Option.map _.query |> Option.defaultValue search,
                                  None
                              )
                          )) ]
            )

        rows.Add(
            renderMenuHint
                frame
                (if snapshot |> Option.exists (fun s -> s.state <> SessionRunState.Closed) then
                     "↑↓ row · Enter toggle/save · ←→ switch tab · Esc back"
                 else
                     "↑↓ row · ←→ switch tab · Esc back")
        )
