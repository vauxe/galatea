namespace Galatea.Tui

open System.Globalization
open Galatea.Protocol

open PanelControls

module internal StatusPanel =
    let internal duration milliseconds =
        let seconds = max 0L milliseconds / 1000L

        let days, hours, minutes, seconds =
            seconds / 86400L, seconds / 3600L % 24L, seconds / 60L % 60L, seconds % 60L

        if days > 0L then
            sprintf "%dd %dh %dm" days hours minutes
        elif hours > 0L then
            sprintf "%dh %dm %ds" hours minutes seconds
        elif minutes > 0L then
            sprintf "%dm %ds" minutes seconds
        else
            sprintf "%ds" seconds

    let internal storage bytes =
        if bytes < 1024L then
            sprintf "%d B" bytes
        else
            let amount, unit =
                if bytes >= 1_073_741_824L then
                    float bytes / 1_073_741_824., "GiB"
                elif bytes >= 1_048_576L then
                    float bytes / 1_048_576., "MiB"
                else
                    float bytes / 1024., "KiB"

            amount.ToString("0.#", CultureInfo.InvariantCulture) + " " + unit

    let private formatContextTokens tokens =
        if tokens < 1000L then
            string<int64> tokens
        elif tokens < 1_000_000L then
            (float tokens / 1000.).ToString("0.#", CultureInfo.InvariantCulture) + "k"
        else
            ClientChrome.formatTokens tokens

    let sections (state: ClientSnapshot) =
        let conversation = ClientState.conversation state
        let session = ClientState.selectedSession state
        let defaults = state.conversationDefaults |> Option.bind _.saved

        let provider =
            session |> Option.bind _.binding.provider |> Option.orElse conversation.provider

        let sessionRows =
            [ match session, conversation.session with
              | Some snapshot, _ ->
                  for title in Option.toList snapshot.title do
                      "Title", emphasized title

                  "Session", emphasized snapshot.session

                  for parent in Option.toList snapshot.parent do
                      "Parent", plain parent

                      "Workspace",
                      plain (
                          if snapshot.workspace_write = Some true then
                              "read-write"
                          else
                              "read-only"
                      )

                  for profile in Option.toList snapshot.profile do
                      "Profile", emphasized profile
              | None, Some id -> "Session", emphasized id
              | None, None -> ()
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
              for _, label, _ in ClientChrome.historyProgress state |> Option.toList do
                  "History", attention label
              if
                  conversation.shellRunning.IsSome
                  || (session
                      |> Option.exists (fun snapshot -> snapshot.state <> SessionRunState.Idle))
              then
                  let label =
                      if state.connected then
                          "Execution"
                      else
                          "Last known execution"

                  label, emphasized (ClientChrome.execution state)

              for activity in ClientChrome.activity state |> Option.toList do
                  "Activity", plain activity.description

              if not state.attention.IsEmpty then
                  "Alerts", attention (string<int> state.attention.Count) ]

        let model, effort, context =
            match session with
            | Some snapshot -> Some snapshot.binding.model, snapshot.binding.reasoning_effort, Some snapshot.context
            | None ->
                let context =
                    defaults
                    |> Option.filter (fun settings -> provider.IsNone || provider = Some settings.provider)
                    |> Option.map (fun settings ->
                        { estimated_tokens = None
                          window_tokens = settings.context_window })

                conversation.model, conversation.effort, context

        let modelRows =
            [ let modelLabel =
                  if state.connected || session.IsNone then
                      "Model"
                  else
                      "Last known model"

              modelLabel, emphasized (defaultArg model "Default")
              "Reasoning effort", plain (defaultArg effort "Default")

              for name in Option.toList provider do
                  "Provider", plain name

              for settings in (defaults |> Option.filter (fun _ -> provider.IsNone) |> Option.toList) do
                  (if session.IsSome then "Default provider" else "Provider"), plain settings.provider

                  for key in Option.toList settings.key_env do
                      "API key env", plain key

                  for path in Option.toList settings.auth_file do
                      "Auth file", plain path

                  if settings.base_url <> "" then
                      "Base URL", plain settings.base_url

              let effectiveProvider =
                  provider |> Option.orElse (defaults |> Option.map _.provider)

              for readiness in
                  effectiveProvider
                  |> Option.bind (fun name ->
                      state.conversationDefaults
                      |> Option.bind (fun settings -> settings.provider_readiness.TryFind name))
                  |> Option.toList do
                  "Credentials",
                  (if readiness.credential_present then
                       plain readiness.status
                   else
                       attention readiness.status)

              for value in Option.toList context do
                  let window = formatContextTokens value.window_tokens

                  let usage =
                      match value.estimated_tokens with
                      | Some estimate -> formatContextTokens estimate + " / " + window
                      | None -> window

                  "Context window", plain (usage + " tokens") ]

        let usageRows =
            [ for snapshot in Option.toList session do
                  let root = ClientState.budgetOwner snapshot state
                  let limit = root |> Option.bind _.budget_limit

                  if snapshot.parent.IsSome && (snapshot.tokens_charged > 0L || limit.IsSome) then
                      "Child charged tokens", plain (string<int64> snapshot.tokens_charged)

                  for owner in Option.toList root do
                      if owner.tokens_charged > 0L || limit.IsSome then
                          let label =
                              if snapshot.parent.IsSome then
                                  "Root charged tokens"
                              else
                                  "Charged tokens"

                          label, plain (string<int64> owner.tokens_charged)

                      for budget in Option.toList limit do
                          let remaining = max 0L (budget - owner.tokens_charged)
                          "Budget", plain (sprintf "%d tokens (%d left)" budget remaining) ]

        let calls =
            [ for snapshot in Option.toList session do
                  let running = ClientState.runningCalls snapshot state

                  if running > 0 then
                      "Running tasks", plain (string<int> running) ]

        [ "Session", sessionRows
          "Model and context", modelRows
          (if state.connected then
               "Usage and budget"
           else
               "Last known usage and budget"),
          usageRows
          "Tasks", calls ]
        |> List.filter (fun (_, rows) -> not rows.IsEmpty)

    let private host frame (status: HostStatusSnapshot) =
        let jump id destination () =
            renderDispatch frame (ClientAction.VisitSession(id, destination))

        let rows =
            [ for session in status.sessions do
                  session.session,
                  (SessionDisplay.name session.title session.selector,
                   plain (
                       sprintf
                           "%s · %d turn steps · %d consecutive tool failures"
                           session.state.key
                           session.turn_steps
                           session.consecutive_tool_failures
                   )),
                  jump session.session (SessionDestination.Panel PanelKind.Status)

                  for task in session.tasks do
                      let elapsed =
                          task.elapsed_ms |> Option.map (sprintf " · %d ms") |> Option.defaultValue ""

                      session.session + ":" + task.task_id,
                      ("  " + task.name, plain (task.state.key + elapsed)),
                      jump session.session (SessionDestination.Call("task/" + task.task_id)) ]

        [ yield renderSectionHeader frame "Host"
          yield
              renderKvGrid
                  frame
                  [ "PID", plain (string<int> status.pid)
                    "Uptime", plain (duration status.uptime_ms)
                    "Connected clients", plain (string<int> status.connected_clients)
                    "Database", plain (storage status.db_bytes)
                    "WAL", plain (storage status.wal_bytes)
                    "Session files", plain (storage status.sessions_dir_bytes)
                    "Leaf task slots",
                    plain (
                        sprintf
                            "%d running · %d queued · %d limit"
                            status.leaf_tasks_running
                            status.leaf_tasks_pending
                            status.leaf_tasks_limit
                    ) ]
          yield renderSectionHeader frame "Active sessions and unfinished tasks"
          if rows.IsEmpty then
              yield mutedNote frame "No active sessions."
          else
              yield renderMenuList frame PanelListSlot.Main rows ]

    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let dispatch = renderDispatch frame
        let button = renderButton frame

        let view = ClientState.conversation state

        let copy control label value =
            button control label (fun () -> dispatch (ClientAction.Copy value))

        let actions =
            [ for parent in ClientState.selectedSession state |> Option.bind _.parent |> Option.toList do
                  yield
                      button PanelButton.OpenParent "Open parent" (fun () ->
                          dispatch (ClientAction.VisitSession(parent, SessionDestination.Panel PanelKind.Status)))
              if not state.connected then
                  yield button PanelButton.Reconnect "Reconnect" (fun () -> dispatch ClientAction.Reconnect)
              if view.workdir <> "" then
                  yield copy PanelButton.CopyPath "Copy full path" view.workdir
              for id in Option.toList view.session do
                  yield copy PanelButton.CopySessionId "Copy session ID" id
              for id in
                  Option.toList (
                      ClientState.selectedSession state
                      |> Option.map _.binding.model
                      |> Option.orElse view.model
                  ) do
                  yield copy PanelButton.CopyModelId "Copy model ID" id ]

        let blocked =
            ClientState.selectedSession state
            |> Option.map (fun snapshot -> ClientState.blockedCalls snapshot.session state)
            |> Option.defaultValue []

        [ if not actions.IsEmpty then
              yield buttons actions

          for heading, rows in sections state do
              yield renderSectionHeader frame heading
              yield renderKvGrid frame rows

          if state.connected then
              for status in Option.toList state.hostStatus do
                  yield! host frame status

          if not blocked.IsEmpty then
              yield renderSectionHeader frame "Blocked calls"

              yield
                  renderMenuList
                      frame
                      PanelListSlot.BlockedCalls
                      (blocked
                       |> List.map (fun call ->
                           call.call,
                           (call.target.name, emphasized call.call),
                           fun () -> dispatch (ClientAction.OpenCall call.call))) ]
