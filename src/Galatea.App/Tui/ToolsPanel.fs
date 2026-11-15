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

module internal ToolsPanel =
    let view (frame: PanelRenderFrame) =

        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let view = ClientState.conversation state
        let listSelections = panel.view.listSelections

        let draftFor = renderDraftFor frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        let snapshot = ClientState.selectedSession state
        let inspection = state.capabilities.TryFind state.selected

        let binding = snapshot |> Option.map (fun selected -> selected.binding)

        rows.Add(
            display
                ReaderSlot.Tools
                "Tools and access"
                (match binding with
                 | Some current ->
                     String.concat
                         "\n"
                         [ "Session: " + snapshot.Value.session
                           "Working directory: " + current.workdir
                           "Selected tools: "
                           + (if current.tools.IsEmpty then
                                  "None"
                              else
                                  String.concat ", " current.tools)
                           "Working directory and access are separate settings. Availability below is a host inspection, not a model request offer." ]
                 | None ->
                     if selectedMetadataMissing then
                         "Session tool binding is unavailable until Session details load."
                     else
                         String.concat
                             "\n"
                             [ "Local conversation draft; no Session-specific tool availability is known."
                               "Candidate directory: " + view.workdir
                               "Candidate model: " + (view.model |> Option.defaultValue "Backend default")
                               "Saved defaults require an admitted Session before capability inspection." ])
        )

        rows.Add(
            button "Edit access" (fun () ->
                change (PanelAction.SetSettingsScope SettingsScope.Session)
                dispatch (ClientAction.OpenPanel PanelKind.Settings))
        )

        let search = draftFor PanelField.CapabilityQuery

        let searchCapabilities () =
            dispatch (ClientAction.RefreshCapabilities(draftFor PanelField.CapabilityQuery, None))

        rows.Add(renderEntryAccept frame "Search capabilities" PanelField.CapabilityQuery search searchCapabilities)
        rows.Add(button "Search" searchCapabilities)

        rows.Add(
            button "Refresh" (fun () ->
                dispatch (
                    ClientAction.RefreshCapabilities(
                        inspection |> Option.map _.query |> Option.defaultValue search,
                        None
                    )
                ))
        )

        match inspection with
        | None -> rows.Add(text "Capability inspection has not loaded.")
        | Some capabilities ->
            let freshness =
                if state.connected then
                    "Inspection snapshot"
                else
                    "Last known inspection (disconnected)"

            rows.Add(
                text (
                    freshness
                    + " · Session "
                    + (if capabilities.sessionId = "" then
                           "unavailable"
                       else
                           capabilities.sessionId)
                )
            )

            rows.Add(text ("Inspection: " + capabilities.status.label))
            capabilities.notice |> Option.iter (fun notice -> rows.Add(text notice))

            let entries = capabilities.entries |> List.sortBy (fun item -> item.kind, item.name)

            if capabilities.status = CapabilityStatus.Ready && entries.IsEmpty then
                rows.Add(text "No capabilities match this search.")

            let label (entry: CapabilityEntry) =
                let selected =
                    match entry.selected with
                    | Some true -> "selected"
                    | Some false -> "not selected"
                    | None -> "selection unavailable"

                let state =
                    match entry.available with
                    | Some true -> "available"
                    | Some false -> "unavailable"
                    | None -> entry.activation |> Option.map _.key |> Option.defaultValue "state unavailable"

                entry.kind.key + " · " + entry.name + " · " + selected + " · " + state

            rows.Add(
                listNamed PanelListSlot.Capabilities (entries |> List.map (fun item -> item.id, label item, ignore))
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

                rows.Add(
                    text (
                        String.concat
                            "\n"
                            [ "Description: " + optional (Some item.description)
                              "Source: " + optional item.source
                              "Contract key: " + optional item.contract_key
                              "Activation: " + optional (item.activation |> Option.map _.key)
                              "Reason: " + optional item.reason
                              if item.shortened then
                                  "Description shortened by the backend." ]
                    )
                ))

            capabilities.cursor
            |> Option.iter (fun cursor ->
                rows.Add(
                    button "More capabilities" (fun () ->
                        dispatch (ClientAction.RefreshCapabilities(capabilities.query, Some cursor)))
                ))
