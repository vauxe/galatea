namespace Galatea.Tui

open Galatea.Protocol

open PanelControls

module internal StatusPanel =
    let private sections (state: ClientSnapshot) =
        let conversation = ClientState.conversation state
        let session = ClientState.selectedSession state

        let sessionRows =
            [ "Conversation", emphasized (ClientChrome.identity 160 state)
              match session, conversation.session with
              | Some snapshot, _ ->
                  "Session", emphasized snapshot.session
                  "Parent", plain (defaultArg snapshot.parent "None (root Session)")
              | None, Some id ->
                  "Session", emphasized id

                  if ClientState.hasPendingMetadata (Some state.selected) state then
                      "Session details", subdued "Loading"
                  else
                      let problem =
                          ClientState.metadataFailure state.selected state
                          |> Option.map (fun reason -> " · " + reason)
                          |> Option.defaultValue ""

                      "Session details", attention ("Unavailable" + problem)
              | None, None -> "Session", subdued "Local draft · not admitted"
              "Directory",
              (if conversation.workdir = "" then
                   attention "Unavailable"
               else
                   plain conversation.workdir)
              for branch in ClientState.gitBranch state |> Option.toList do
                  "Git branch", emphasized branch
              "Connection",
              (if state.connected then
                   emphasized "connected"
               else
                   attention "disconnected")
              match state.host |> Option.map _.mode with
              | Some HostMode.Standalone ->
                  "Launch mode", plain "Standalone"
                  "Quit", plain "Stop this agent and all its Sessions."
              | Some HostMode.Shared ->
                  "Launch mode", plain "Shared"
                  "Quit", plain "Disconnect this client. Shared agent work continues."
              | None -> "Launch mode", subdued "Unavailable"
              for _, label, _ in ClientChrome.historyProgress state |> Option.toList do
                  "History", attention label
              let executionLabel =
                  if state.connected then
                      "Execution"
                  else
                      "Last known execution"

              executionLabel, emphasized (ClientChrome.execution state)

              for _, description in ClientChrome.activity state |> Option.toList do
                  "Activity", plain description

              for owner in session |> Option.bind _.owner_host |> Option.toList do
                  "Owner", attention ("host " + owner + " · read-only here")

              if not state.attention.IsEmpty then
                  "Known Sessions needing attention", attention (string<int> state.attention.Count) ]

        let modelRows =
            match session with
            | Some snapshot ->
                [ (if state.connected then "Model" else "Last known model"), emphasized snapshot.binding.model
                  "Reasoning", plain (defaultArg snapshot.binding.reasoning_effort "Default")
                  "Context window",
                  plain (
                      sprintf
                          "%s / %d tokens"
                          (snapshot.context.estimated_tokens
                           |> Option.map string<int64>
                           |> Option.defaultValue "Unavailable")
                          snapshot.context.window_tokens
                  ) ]
            | None when conversation.session.IsSome -> []
            | None ->
                [ "Candidate model", plain (defaultArg conversation.model "Backend default")
                  "Candidate reasoning", plain (defaultArg conversation.effort "Default") ]

        let usageRows =
            session
            |> Option.map (fun snapshot ->
                let isChild = snapshot.root <> snapshot.session

                [ "Budget owner", plain snapshot.root

                  if isChild then
                      "Child charged tokens", plain (string<int64> snapshot.tokens_charged)

                  match ClientState.budgetOwner snapshot state with
                  | Some root ->
                      let usage =
                          match root.budget_limit, ClientState.balance snapshot state with
                          | Some limit, Some remaining ->
                              sprintf "%d / %d (%d left)" root.tokens_charged limit remaining
                          | _ -> string<int64> root.tokens_charged

                      (if isChild then "Root charged tokens" else "Charged tokens"), plain usage

                      if root.budget_limit.IsNone then
                          "Total token budget", subdued "No limit"
                  | None -> "Root budget", subdued "Unavailable" ])
            |> Option.defaultValue []

        let calls =
            session
            |> Option.map (fun snapshot ->
                [ "Running calls", plain (string<int> (ClientState.runningCalls snapshot state))
                  "Allowed tools",
                  plain (
                      if snapshot.binding.tools.IsEmpty then
                          "None"
                      else
                          String.concat ", " snapshot.binding.tools
                  ) ])
            |> Option.defaultValue []

        [ "Session", sessionRows
          "Model and context", modelRows
          (if state.connected then
               "Usage and budget"
           else
               "Last known usage and budget"),
          usageRows
          "Calls and access", calls ]
        |> List.filter (fun (_, rows) -> not rows.IsEmpty)

    let private blockedCalls state =
        ClientState.selectedSession state
        |> Option.map (fun snapshot -> ClientState.blockedCalls snapshot.session state)
        |> Option.defaultValue []

    let private format (sections: (string * (string * PanelValue) list) list) blocked notice =
        [ for title, rows in sections do
              yield title

              for key, value in rows do
                  yield key + ": " + ClientChrome.singleLine value.text

              yield ""
          for call in blocked do
              yield "Blocked call: " + ClientChrome.singleLine call.call
          if not (System.String.IsNullOrEmpty notice) then
              yield notice ]
        |> String.concat "\n"

    let copyText state =
        format (sections state) (blockedCalls state) (ClientState.noticeDetails state)

    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let listNamed = renderMenuList frame
        let sections = sections state
        let blocked = blockedCalls state

        [ yield renderInspectorTabs frame

          yield
              buttons
                  [ button PanelButton.CopyStatus "Copy full status" (fun () ->
                        dispatch (ClientAction.Copy(copyText state)))
                    for parent in ClientState.selectedSession state |> Option.bind _.parent |> Option.toList do
                        button PanelButton.OpenParent "Open parent" (fun () ->
                            dispatch (ClientAction.VisitSession(parent, SessionDestination.Panel PanelKind.Status)))
                    if not state.connected then
                        button PanelButton.Reconnect "Reconnect" (fun () -> dispatch ClientAction.Reconnect) ]

          for heading, rows in sections do
              yield renderSectionHeader frame heading
              yield renderKvGrid frame rows

          if not blocked.IsEmpty then
              yield renderSectionHeader frame "Blocked calls"

              yield
                  listNamed
                      PanelListSlot.BlockedCalls
                      (blocked
                       |> List.map (fun call ->
                           call.call,
                           (call.target.name, emphasized call.call),
                           fun () -> dispatch (ClientAction.OpenCall call.call)))

          yield renderMenuHint frame "←→ switch tab · Esc back" ]
