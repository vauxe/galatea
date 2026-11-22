namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal BudgetPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let dispatch = renderDispatch frame
        let draftFor = renderDraftFor frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame
        let entry = renderEntry frame

        [ yield (renderInspectorTabs frame)

          match ClientState.selectedSession state with
          | None when selectedMetadataMissing ->
              yield (mutedNote frame "Budget information is unavailable until Session details load.")
          | None ->
              yield (renderSectionHeader frame "Token Allocation")
              yield (mutedNote frame "No Session budget exists for this local draft.")
          | Some selected ->
              let owner = selected.root
              let isRoot = owner = selected.session
              let root = ClientState.budgetOwner selected state

              let budgetValue show =
                  match root with
                  | Some snapshot -> show snapshot |> optionalValue (subdued "No configured budget")
                  | None -> attention "Unavailable"

              let limit =
                  budgetValue (fun snapshot -> snapshot.budget_limit |> Option.map string<int64>)

              let balance =
                  budgetValue (fun _ -> ClientState.balance selected state |> Option.map string<int64>)

              yield (renderSectionHeader frame "Token Allocation")

              yield
                  (renderKvGrid
                      frame
                      [ "Budget owner", emphasized owner
                        "Scope",
                        emphasized (
                            if isRoot then
                                "root and descendants"
                            else
                                "shared root budget"
                        )
                        "Token limit", limit
                        "Charged tokens",
                        (root
                         |> Option.map (fun snapshot -> string<int64> snapshot.tokens_charged)
                         |> optionalValue (attention "Unavailable"))
                        "Remaining balance", balance ])

              if not isRoot then
                  yield
                      (buttons
                          [ button PanelButton.OpenRootBudget "Open root budget" (fun () ->
                                dispatch (ClientAction.VisitSession(owner, SessionDestination.Panel PanelKind.Budget))) ])
              elif selected.state <> SessionRunState.Closed then
                  yield (renderSectionHeader frame "Adjust Limit")
                  yield (entry "New total token budget" PanelField.TokenBudget (draftFor PanelField.TokenBudget))

                  let pending =
                      state.pending
                      |> Map.exists (fun _ request ->
                          request.target = state.selected
                          && (match request.request with
                              | Request.Control(_, ControlRequest.Budget _) -> true
                              | _ -> false))

                  if pending then
                      yield (text "Budget change pending; the balance above is the last recorded value.")

                  yield
                      (buttons
                          [ button PanelButton.ApplyBudget "Apply new total" (fun () ->
                                dispatch ClientAction.SubmitTokenBudget) ]) ]
