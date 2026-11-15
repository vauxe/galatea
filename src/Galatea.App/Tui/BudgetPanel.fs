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

module internal BudgetPanel =
    let view (frame: PanelRenderFrame) =
        let fieldText =
            (fun field fallback ->
                ClientEditors.panelText frame.actions.target field fallback (frame.actions.current ()))

        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let draftFor = renderDraftFor frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame
        let entry = renderEntry frame
        let control = renderControl frame
        let display = renderDisplay frame

        match ClientState.selectedSession state with
        | None when selectedMetadataMissing ->
            rows.Add(text "Budget information is unavailable until Session details load.")
        | None -> rows.Add(text "No Session budget exists for this local draft.")
        | Some selected ->
            let owner = selected.budget_owner
            let isRoot = owner = selected.session
            let metadataKnown = not (String.IsNullOrEmpty owner)

            let limit =
                if metadataKnown then
                    selected.budget_limit
                    |> Option.map string<int64>
                    |> Option.defaultValue "No configured budget"
                else
                    "Unavailable"

            let balance =
                if metadataKnown then
                    selected.balance
                    |> Option.map string<int64>
                    |> Option.defaultValue "No configured budget"
                else
                    "Unavailable"

            rows.Add(
                display
                    ReaderSlot.Budget
                    "Budget"
                    (String.concat
                        "\n"
                        [ "Budget owner: " + (if metadataKnown then owner else "Unavailable")
                          "Scope: "
                          + (if not metadataKnown then
                                 "Unavailable"
                             elif isRoot then
                                 "root and descendants"
                             else
                                 "shared root budget; this child has no separate allocation")
                          "Current total token limit: " + limit
                          "Reported charged tokens: " + string<int64> selected.tokens_charged
                          "Reported remaining balance: " + balance
                          "Charges include reservations and descendant work. This token limit is not a monetary spending guarantee." ])
            )

            if metadataKnown && not isRoot then
                rows.Add(
                    button "Open root budget" (fun () ->
                        dispatch (ClientAction.VisitSession(owner, ClientAction.OpenPanel PanelKind.Budget)))
                )
            elif metadataKnown && selected.state <> SessionRunState.Ended then
                rows.Add(
                    text
                        "Enter a new total token budget. It must be nonnegative and can only increase; the backend checks the current limit."
                )

                rows.Add(entry "New total token budget" PanelField.TokenBudget (draftFor PanelField.TokenBudget))

                let pending =
                    state.pending
                    |> Map.exists (fun _ request ->
                        request.target = state.selected
                        && (match request.request with
                            | Request.Control(_, ControlRequest.Budget _) -> true
                            | _ -> false))

                if pending then
                    rows.Add(text "Budget change pending; the balance above is the last recorded value.")

                rows.Add(
                    button "Apply new total" (fun () ->
                        let proposed = fieldText PanelField.TokenBudget (draftFor PanelField.TokenBudget)

                        match Int64.TryParse proposed with
                        | true, value when value >= 0L ->
                            control (fun session -> ControlRequest.Budget(session, value))
                        | _ ->
                            dispatch (
                                ClientAction.ValidationFailed(
                                    ClientOperation.Budget,
                                    "Enter a nonnegative integer total token budget."
                                )
                            ))
                )
