namespace Galatea.Tui

open System
open System.Security.Cryptography
open System.Text
open Galatea.Terminal
open Galatea.Protocol

/// Shared context for the conversation and fullscreen browsers.
module ClientChrome =
    let private singleLine (text: string) =
        text
        |> Seq.map (fun c -> if Char.IsControl c then ' ' else c)
        |> Seq.toArray
        |> String

    let private prefix columns (text: string) =
        let mutable remaining = max 0 columns

        text
        |> TextWidth.clusters
        |> Seq.takeWhile (fun struct (start, length) ->
            let width = TextWidth.cluster text start length
            remaining <- remaining - width
            remaining >= 0)
        |> Seq.map (fun struct (start, length) -> text.Substring(start, length))
        |> String.concat ""

    let private suffix columns (text: string) =
        let mutable remaining = max 0 columns

        text
        |> TextWidth.clusters
        |> Seq.toArray
        |> Array.rev
        |> Seq.takeWhile (fun struct (start, length) ->
            let width = TextWidth.cluster text start length
            remaining <- remaining - width
            remaining >= 0)
        |> Seq.map (fun struct (start, length) -> text.Substring(start, length))
        |> Seq.toArray
        |> Array.rev
        |> String.concat ""

    let abbreviateWithSymbols simple columns text =
        let marker = if simple then "..." else "…"

        if TextWidth.measure text <= columns then text
        elif columns <= marker.Length then prefix columns marker
        else prefix (columns - marker.Length) text + marker

    let abbreviate columns text =
        abbreviateWithSymbols false columns text

    let private shortId (state: ClientSnapshot) (id: string) =
        let candidates = state.sessions |> Map.toList |> List.map fst

        let length =
            [ min 4 id.Length .. id.Length ]
            |> List.tryFind (fun length ->
                let value = id.Substring(0, length)

                candidates
                |> List.forall (fun other -> other = id || not (other.StartsWith(value, StringComparison.Ordinal))))
            |> Option.defaultValue id.Length

        id.Substring(0, length)

    let identity columns (state: ClientSnapshot) =
        let abbreviate = abbreviateWithSymbols state.interaction.preferences.simpleSymbols
        let conversation = ClientState.conversation state

        match conversation.session with
        | None -> abbreviate columns "New conversation"
        | Some id ->
            let title =
                state.sessions.TryFind id |> Option.bind _.title |> Option.map singleLine

            let label = title |> Option.defaultValue ("#" + shortId state id)

            let duplicate =
                title
                |> Option.exists (fun title ->
                    state.sessions
                    |> Map.exists (fun other session ->
                        other <> id && session.title |> Option.map singleLine = Some title))

            if not duplicate && TextWidth.measure label <= columns then
                label
            else
                let suffix = "#" + shortId state id
                // Long shared prefixes must not become indistinguishable after clipping.
                let suffix =
                    if TextWidth.measure suffix <= columns then
                        suffix
                    else
                        let digest = SHA256.HashData(Encoding.UTF8.GetBytes id) |> Convert.ToHexStringLower
                        "#" + prefix (max 0 (columns - 1)) digest

                if TextWidth.measure suffix >= columns then
                    abbreviate columns suffix
                else
                    let name =
                        abbreviate (columns - TextWidth.measure suffix - 1) (title |> Option.defaultValue "")

                    if name = "" then suffix else name + " " + suffix

    let private selected (state: ClientSnapshot) =
        (ClientState.conversation state).session |> Option.bind state.sessions.TryFind

    let private historyProgress (state: ClientSnapshot) =
        let view = ClientState.conversation state

        selected state
        |> Option.filter (fun snapshot ->
            state.connected
            && state.sessionInstance = Some snapshot.instance
            && snapshot.history_position > defaultArg view.historyThrough 0L)
        |> Option.map (fun _ ->
            if view.historyRequest.IsSome then
                false, "Syncing", "History: syncing to the received Session snapshot."
            else
                true, "History gap", "History: incomplete; reload history to retry.")

    let execution (state: ClientSnapshot) =
        let snapshot = selected state

        let agent =
            snapshot
            |> Option.map _.state.key
            |> Option.defaultValue (
                if (ClientState.conversation state).session.IsSome then
                    "Unavailable"
                else
                    "Idle"
            )
            |> singleLine

        let view = ClientState.conversation state

        if view.shellRunning.IsSome then
            let shell =
                if view.shellPending then
                    "Shell stopping"
                else
                    "Shell running"

            let idle =
                match snapshot with
                | Some session -> session.state = SessionRunState.Idle
                | None -> view.session.IsNone

            if idle then shell else shell + "; " + agent
        else
            agent

    /// The activity identity changes only when the observed work changes, not on each delta.
    let activity (state: ClientSnapshot) =
        let view = ClientState.conversation state

        match view.shellRunning with
        | Some id ->
            Some(
                "shell:" + id,
                if view.shellPending then
                    "Stopping shell"
                else
                    "Running local shell"
            )
        | None ->
            let active =
                state.calls
                |> Map.toSeq
                |> Seq.map snd
                |> Seq.filter (fun call -> Some call.session = view.session && call.state = CallRunState.Running)
                |> Seq.sortBy (fun call -> call.sequence, call.call)
                |> Seq.toList

            match active with
            | call :: _ ->
                let name =
                    if call.target.isModel then
                        "Waiting for model"
                    else
                        "Running " + singleLine call.target.name

                let extra =
                    if active.Length > 1 then
                        sprintf " (+%d)" (active.Length - 1)
                    else
                        ""

                Some(call.call, name + extra)
            | [] ->
                match selected state with
                | Some session when session.state = SessionRunState.Running || session.running_calls > 0 ->
                    Some("session:" + session.session, "Working")
                | _ -> None

    let private values values =
        if List.isEmpty values then
            "None"
        else
            values |> List.map singleLine |> String.concat ", "

    let details (state: ClientSnapshot) =
        let conversation = ClientState.conversation state
        let session = selected state
        let stale = if state.connected then "" else "Last known "

        [ "Conversation: " + identity 160 state
          match session with
          | Some session ->
              "Session: " + singleLine session.session

              "Parent: "
              + (session.parent
                 |> Option.map singleLine
                 |> Option.defaultValue "None (root Session)")
          | None when conversation.session.IsSome ->
              "Session: " + singleLine conversation.session.Value

              if ClientState.hasPendingMetadata (Some state.selected) state then
                  "Session details: loading"
              else
                  "Session details: unavailable"
                  + (ClientState.metadataFailure state.selected state
                     |> Option.map (fun reason -> " · " + singleLine reason)
                     |> Option.defaultValue "")
          | None -> "Local draft: not yet admitted"
          "Directory: "
          + (if conversation.workdir = "" then
                 "Unavailable"
             else
                 singleLine conversation.workdir)
          match ClientState.gitBranch state with
          | Some branch -> "Git branch: " + singleLine branch
          | None -> ()
          "Connection: " + (if state.connected then "connected" else "disconnected")
          match historyProgress state with
          | Some(_, _, description) -> description
          | None -> ()
          match state.host |> Option.map _.mode with
          | Some HostMode.Standalone ->
              "Launch mode: Standalone"
              "Quit: stop this agent and all its Sessions."
          | Some HostMode.Shared ->
              "Launch mode: Shared"
              "Quit: disconnect this client; shared agent work continues."
          | None -> "Launch mode: unavailable"
          (if state.connected then
               "Execution: "
           else
               "Last known execution: ")
          + execution state
          match activity state with
          | Some(_, description) -> stale + "Activity: " + description
          | None -> ()
          "Known Sessions needing attention: " + string state.attention.Count
          "Attention counts reflect received Session snapshots."
          ""
          "Model and context"
          match session with
          | Some session ->
              stale + "Model: " + singleLine session.binding.model

              "Reasoning: "
              + (session.binding.reasoning_effort
                 |> Option.map singleLine
                 |> Option.defaultValue "Default")

              "Estimated context: "
              + (session.context.estimated_tokens
                 |> Option.map string
                 |> Option.defaultValue "Unavailable")
              + " / "
              + string session.context.window_tokens
              + " tokens"

              ""

              (if state.connected then
                   "Usage and budget"
               else
                   "Last known usage and budget")

              "Budget owner: "
              + (if String.IsNullOrEmpty session.budget_owner then
                     "Unavailable"
                 else
                     singleLine session.budget_owner)

              "Charged tokens (including reservations): " + string session.tokens_charged

              "Total token budget: "
              + (if String.IsNullOrEmpty session.budget_owner then
                     "Unavailable"
                 else
                     session.budget_limit
                     |> Option.map string
                     |> Option.defaultValue "Not configured")

              "Remaining tokens: "
              + (session.balance
                 |> Option.map string
                 |> Option.defaultValue "No configured limit")

              "Root and children share this budget; token charges are not a monetary bill."
              ""
              "Goal"

              match session.goal with
              | Some goal ->
                  "State: "
                  + singleLine goal.state.key
                  + " (revision "
                  + string goal.revision
                  + ")"

                  "Objective: " + goal.objective
                  "Reason: " + (if goal.reason = "" then "Not supplied" else goal.reason)


              | None -> "No goal"

              ""
              "Goal and access"
              "Running Calls: " + string session.running_calls
              "Blocked Calls: " + values session.blocked_calls
              "Selected tools: " + values session.binding.tools
              "Readable paths: " + values session.binding.read_scope
              "Writable paths: " + values session.binding.write_scope
              "Selected tools do not establish which declarations a model request received."
          | None when conversation.session.IsSome ->
              "Model, context, budget, goal and access: unavailable until Session details load."
          | None ->
              "Candidate model: "
              + (conversation.model
                 |> Option.map singleLine
                 |> Option.defaultValue "Backend default")

              "Candidate reasoning: "
              + (conversation.effort |> Option.map singleLine |> Option.defaultValue "Default")

              "Usage and access become Session facts after the first admission."
          if not state.feedback.conditions.IsEmpty then
              ""
              "Warnings"
              ClientState.noticeDetails state
          else
              yield! state.notice |> Option.toList ]
        |> String.concat "\n"

    /// Keep the last path component recognizable without claiming the shortened value is exact.
    let directory simple columns (path: string) =
        let path = singleLine path

        let home =
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('/', '\\')

        let path =
            if home <> "" && path = home then
                "~"
            elif
                home <> ""
                && (path.StartsWith(home + "/", StringComparison.Ordinal)
                    || path.StartsWith(home + "\\", StringComparison.Ordinal))
            then
                "~" + path.Substring(home.Length)
            else
                path

        if TextWidth.measure path <= columns then
            path
        else
            let trimmed = path.TrimEnd('/', '\\')
            let index = trimmed.LastIndexOfAny [| '/'; '\\' |]
            let basename = if index < 0 then trimmed else trimmed.Substring(index + 1)
            let marker = if simple then ".../" else "…/"

            if TextWidth.measure (marker + basename) <= columns then
                marker + basename
            elif columns <= TextWidth.measure marker then
                prefix columns marker
            else
                marker + suffix (columns - TextWidth.measure marker) basename

    [<RequireQualifiedAccess>]
    type private StatusRole =
        | Primary
        | Accent
        | Secondary
        | Attention
        | Error

    type private StatusField =
        { order: int
          role: StatusRole
          value: string
          limit: int
          minimum: int
          whole: bool }

    let private statusParts columns mainActivityVisible (state: ClientSnapshot) =
        let simple = state.interaction.preferences.simpleSymbols
        let abbreviate = abbreviateWithSymbols simple
        let separator = if simple then "; " else " · "
        let columns = max 1 columns
        let conversation = ClientState.conversation state
        let session = selected state

        let model =
            match session with
            | Some value -> Some value.binding.model
            | None when conversation.session.IsNone -> conversation.model
            | None -> None

        let reasoning =
            match session with
            | Some value -> value.binding.reasoning_effort
            | None when conversation.session.IsNone -> conversation.effort
            | None -> None

        let context =
            session
            |> Option.bind (fun value ->
                match value.context.estimated_tokens with
                | Some estimated when value.context.window_tokens > 0L ->
                    let percent =
                        Math.Round(100.0 * float estimated / float value.context.window_tokens)

                    let role =
                        if percent >= 95.0 then StatusRole.Error
                        elif percent >= 80.0 then StatusRole.Attention
                        else StatusRole.Primary

                    Some(sprintf "Context ~%.0f%%" percent, role)
                | _ -> None)

        let exceptionState =
            if not state.connected then
                Some(StatusRole.Attention, if columns < 32 then "Offline" else "Disconnected")
            else
                match session with
                | Some value when value.state = SessionRunState.Failed -> Some(StatusRole.Error, "Failed")
                | Some value when value.state = SessionRunState.Paused -> Some(StatusRole.Attention, "Paused")
                | Some value when value.state = SessionRunState.Stopped -> Some(StatusRole.Attention, "Stopped")
                | Some value when value.state = SessionRunState.Blocked || not value.blocked_calls.IsEmpty ->
                    Some(StatusRole.Attention, "Blocked")
                | Some value when value.goal |> Option.exists (fun goal -> goal.state = GoalRunState.Waiting) ->
                    Some(StatusRole.Attention, "Waiting")
                | Some value when value.goal |> Option.exists (fun goal -> goal.state = GoalRunState.Verifying) ->
                    Some(StatusRole.Secondary, "Verifying")
                | Some value when value.state = SessionRunState.Ended -> Some(StatusRole.Secondary, "Ended")
                | None when conversation.session.IsSome -> Some(StatusRole.Attention, "Unavailable")
                | _ -> None

        let ordinaryActivity =
            if mainActivityVisible || exceptionState.IsSome then
                None
            elif conversation.shellRunning.IsSome then
                Some(execution state)
            else
                session
                |> Option.bind (fun value ->
                    if
                        value.running_calls > 0
                        || List.contains
                            value.state
                            [ SessionRunState.Running; SessionRunState.Working; SessionRunState.Runnable ]
                    then
                        Some(execution state)
                    else
                        None)

        let field order role limit minimum whole value =
            value
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.map (fun value ->
                { order = order
                  role = role
                  value = singleLine value
                  limit = limit
                  minimum = minimum
                  whole = whole })

        let optional =
            state.interaction.preferences.statusFields
            |> List.mapi (fun index name ->
                let value, role, whole =
                    match name with
                    | StatusFieldKind.Model -> model, StatusRole.Accent, false
                    | StatusFieldKind.Reasoning -> reasoning, StatusRole.Secondary, true
                    | StatusFieldKind.Context ->
                        context |> Option.map fst,
                        context |> Option.map snd |> Option.defaultValue StatusRole.Primary,
                        true
                    | StatusFieldKind.Tokens ->
                        session |> Option.map (fun value -> string value.tokens_charged + " tokens"),
                        StatusRole.Primary,
                        true
                    | StatusFieldKind.Budget ->
                        session
                        |> Option.bind (fun value ->
                            value.balance |> Option.map (fun amount -> string amount + " left")),
                        StatusRole.Primary,
                        true

                field (3 + index) role columns 3 whole value
                |> Option.map (fun value -> name, value))
            |> List.choose id

        let contextFirst =
            if exceptionState.IsSome then
                optional
                |> List.filter (fun candidate -> fst candidate = StatusFieldKind.Context)
                |> List.map snd
            else
                []

        // Choose compact fields by importance, then put saved optional fields
        // back in their selected order. Numbers are either complete or absent.
        let candidates =
            [ field
                  101
                  StatusRole.Attention
                  columns
                  2
                  true
                  (if state.attention.IsEmpty then
                       None
                   else
                       Some("!" + string state.attention.Count))
              exceptionState
              |> Option.bind (fun (role, value) -> field 100 role columns 4 true (Some value))
              historyProgress state
              |> Option.bind (fun (failed, label, _) ->
                  let role =
                      if failed then
                          StatusRole.Attention
                      else
                          StatusRole.Secondary

                  field 102 role columns 4 true (Some label))
              field
                  -1
                  StatusRole.Primary
                  columns
                  6
                  true
                  (state.host
                   |> Option.map (fun host ->
                       match host.mode with
                       | HostMode.Standalone -> "Standalone"
                       | HostMode.Shared -> "Shared"))
              field
                  2
                  StatusRole.Primary
                  (if conversation.session.IsNone then
                       16
                   else
                       min 20 (max 8 (columns / 6)))
                  4
                  false
                  (Some(identity 160 state)) ]
            |> List.choose id
            |> fun essential ->
                essential
                @ contextFirst
                @ (field 0 StatusRole.Secondary (min 20 (max 8 (columns / 5))) 4 false (Some conversation.workdir)
                   |> Option.toList)
                @ (optional
                   |> List.map snd
                   |> List.filter (fun candidate -> not (List.contains candidate contextFirst)))
                @ (field
                    1
                    StatusRole.Secondary
                    (min 16 (max 8 (columns / 6)))
                    5
                    false
                    (ClientState.gitBranch state |> Option.map (fun value -> "git:" + value))
                   |> Option.toList)
                @ (field 100 StatusRole.Accent 18 4 true ordinaryActivity |> Option.toList)

        let mutable used = 0

        let selected =
            [ for candidate in candidates do
                  let room = columns - used - (if used = 0 then 0 else TextWidth.measure separator)
                  let width = min candidate.limit room

                  if width >= candidate.minimum then
                      let value =
                          if candidate.order = 0 then
                              directory simple width candidate.value
                          elif candidate.order = 2 then
                              identity width state
                          elif candidate.whole && TextWidth.measure candidate.value > width then
                              ""
                          else
                              abbreviate width candidate.value

                      if value <> "" then
                          used <-
                              used
                              + TextWidth.measure value
                              + (if used = 0 then 0 else TextWidth.measure separator)

                          yield candidate.order, candidate.role, value ]
            |> List.sortBy (fun (order, _, _) -> order)

        if selected.IsEmpty then
            [ StatusRole.Secondary, prefix columns (if simple then "..." else "…") ]
        else
            [ for index, (_, role, value) in selected |> List.indexed do
                  if index > 0 then
                      yield StatusRole.Secondary, separator

                  yield role, value ]

    let status columns state =
        statusParts columns false state |> List.map snd |> String.concat ""

    let statusWithActivity columns mainActivityVisible state =
        statusParts columns mainActivityVisible state
        |> List.map snd
        |> String.concat ""

    /// Keep semantic colors attached to fields through abbreviation and clipping.
    let statusSpansWithActivity (palette: TerminalPalette) columns mainActivityVisible state =
        statusParts columns mainActivityVisible state
        |> List.map (fun (role, text) ->
            let color =
                match role with
                | StatusRole.Primary -> palette.Foreground
                | StatusRole.Accent -> palette.Accent
                | StatusRole.Secondary -> palette.Muted
                | StatusRole.Attention -> palette.Attention
                | StatusRole.Error -> palette.Error

            Ui.span text (TerminalTheme.foreground color))

    let statusSpans (palette: TerminalPalette) columns state =
        statusSpansWithActivity palette columns false state
