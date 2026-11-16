namespace Galatea.Tui

open System
open Galatea.Protocol

open PanelControls

module internal StatusPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let button = renderButton frame
        let listNamed = renderListNamed frame

        let content = ClientChrome.details state
        let conversation = ClientState.conversation state
        let sessionOpt = ClientState.selectedSession state
        let parentOpt = sessionOpt |> Option.bind _.parent

        let selectedMetadataMissing = conversation.session.IsSome && sessionOpt.IsNone

        rows.Add(renderInspectorTabs frame)

        if not selectedMetadataMissing then
            let launchMode =
                match state.host |> Option.map _.mode with
                | Some HostMode.Standalone -> "Standalone"
                | Some HostMode.Shared -> "Shared"
                | None -> ""

            let connectionVal =
                let conn = if state.connected then "connected" else "disconnected"
                if launchMode = "" then conn else conn + " · " + launchMode

            let directoryVal =
                if conversation.workdir = "" then
                    "Unavailable"
                else
                    ClientChrome.directory false 44 conversation.workdir

            let executionVal =
                let exec = ClientChrome.execution state

                match ClientChrome.activity state with
                | Some(_, description) when description <> "" && description <> exec -> exec + " · " + description
                | _ -> exec

            let sessionPairs =
                [ yield "Conversation", ClientChrome.identity 44 state
                  match sessionOpt with
                  | Some s ->
                      yield "Session", s.session

                      match s.parent with
                      | Some p -> yield "Parent", p
                      | None -> ()
                  | None -> yield "Session", "Local draft · not admitted"
                  yield "Directory", directoryVal
                  match ClientState.gitBranch state with
                  | Some branch -> yield "Git branch", branch
                  | None -> ()
                  yield "Connection", connectionVal
                  yield
                      (if state.connected then
                           "Execution"
                       else
                           "Last known execution"),
                      executionVal
                  if state.attention.Count > 0 then
                      yield "Attention", sprintf "%d sessions" state.attention.Count ]

            rows.Add(renderSectionHeader frame "Session")
            rows.Add(renderKvGrid frame sessionPairs)

            rows.Add(renderSectionHeader frame "Model & Usage")

            match sessionOpt with
            | Some s ->
                let effortVal = s.binding.reasoning_effort |> Option.defaultValue "default"

                let contextVal =
                    sprintf
                        "%s / %d tokens"
                        (s.context.estimated_tokens
                         |> Option.map string<int64>
                         |> Option.defaultValue "Unavailable")
                        s.context.window_tokens

                let tokensVal =
                    match s.budget_limit with
                    | Some limit ->
                        let left =
                            s.balance |> Option.map string<int64> |> Option.defaultValue "Unavailable"

                        sprintf "%d / %d (%s left)" s.tokens_charged limit left
                    | None -> sprintf "%d charged · no limit" s.tokens_charged

                rows.Add(
                    renderKvGrid
                        frame
                        [ yield "Model", s.binding.model + " · " + effortVal
                          yield "Context window", contextVal
                          yield "Tokens", tokensVal
                          if not (String.IsNullOrEmpty s.budget_owner) && s.budget_owner <> s.session then
                              yield "Budget owner", s.budget_owner
                          match s.goal with
                          | Some g ->
                              let goalText =
                                  if g.objective = "" then
                                      sprintf "%s (rev %d)" g.state.key g.revision
                                  else
                                      sprintf "%s · %s" g.state.key g.objective

                              yield "Goal", goalText
                          | None -> ()
                          if s.running_calls > 0 then
                              yield "Running calls", string<int> s.running_calls
                          if not s.binding.tools.IsEmpty then
                              yield "Allowed tools", String.concat ", " s.binding.tools ]
                )
            | None ->
                rows.Add(
                    renderKvGrid
                        frame
                        [ "Model", (conversation.model |> Option.defaultValue "Backend default")
                          "Reasoning effort", (conversation.effort |> Option.defaultValue "default") ]
                )

        let blocked = sessionOpt |> Option.map _.blocked_calls |> Option.defaultValue []

        if not blocked.IsEmpty then
            rows.Add(renderSectionHeader frame "Blocked Calls")

            rows.Add(
                listNamed
                    PanelListSlot.BlockedCalls
                    (blocked
                     |> List.map (fun callId ->
                         let target =
                             state.calls.TryFind callId
                             |> Option.map _.target.name
                             |> Option.defaultValue "Call"

                         callId,
                         formatMenuRow frame.width target callId,
                         fun () -> dispatch (ClientAction.OpenCall callId)))
            )

        rows.Add(
            buttons
                [ button "Copy full status" (fun () -> dispatch (ClientAction.Copy content))
                  match parentOpt with
                  | Some parent ->
                      button "Open parent" (fun () ->
                          dispatch (ClientAction.VisitSession(parent, ClientAction.OpenPanel PanelKind.Status)))
                  | None -> ()
                  if not state.connected then
                      button "Reconnect" actions.reconnect ]
        )

        rows.Add(renderMenuHint frame "←→ switch tab · Esc back")
