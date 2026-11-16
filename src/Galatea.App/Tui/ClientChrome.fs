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
        let abbreviate = abbreviateWithSymbols false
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
          match session, conversation.session with
          | Some session, _ ->
              "Session: " + singleLine session.session

              "Parent: "
              + (session.parent
                 |> Option.map singleLine
                 |> Option.defaultValue "None (root Session)")
          | None, Some sessionId ->
              "Session: " + singleLine sessionId

              if ClientState.hasPendingMetadata (Some state.selected) state then
                  "Session details: loading"
              else
                  "Session details: unavailable"
                  + (ClientState.metadataFailure state.selected state
                     |> Option.map (fun reason -> " · " + singleLine reason)
                     |> Option.defaultValue "")
          | None, None -> "Local draft: not yet admitted"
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
          "Known Sessions needing attention: " + string<int> state.attention.Count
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
                 |> Option.map string<int64>
                 |> Option.defaultValue "Unavailable")
              + " / "
              + string<int64> session.context.window_tokens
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

              "Charged tokens (including reservations): "
              + string<int64> session.tokens_charged

              "Total token budget: "
              + (if String.IsNullOrEmpty session.budget_owner then
                     "Unavailable"
                 else
                     session.budget_limit
                     |> Option.map string<int64>
                     |> Option.defaultValue "Not configured")

              "Remaining tokens: "
              + (session.balance
                 |> Option.map string<int64>
                 |> Option.defaultValue "No configured limit")

              "Root and children share this budget; token charges are not a monetary bill."
              ""
              "Goal"

              match session.goal with
              | Some goal ->
                  "State: "
                  + singleLine goal.state.key
                  + " (revision "
                  + string<int64> goal.revision
                  + ")"

                  "Objective: " + goal.objective
                  "Reason: " + (if goal.reason = "" then "Not supplied" else goal.reason)


              | None -> "No goal"

              ""
              "Goal and access"
              "Running Calls: " + string<int> session.running_calls
              "Blocked Calls: " + values session.blocked_calls
              "Selected tools: " + values session.binding.tools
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

    let formatTokens (count: int64) =
        let n = max 0L count

        if n < 1000L then
            string<int64> n
        elif n < 10000L then
            let scaled = Math.Round(float n / 100.0) / 10.0
            sprintf "%.1fk" scaled
        elif n < 1_000_000L then
            sprintf "%.0fk" (Math.Round(float n / 1000.0))
        else
            sprintf "%.1fM" (Math.Round(float n / 100_000.0) / 10.0)

    let pulseGlyph simple (pulseFrame: int) =
        let frames =
            if simple then
                [| "-"; "\\"; "|"; "/" |]
            else
                [| "⠋"; "⠙"; "⠹"; "⠸"; "⠼"; "⠴"; "⠦"; "⠧"; "⠇"; "⠏" |]

        let index = ((pulseFrame % frames.Length) + frames.Length) % frames.Length
        frames[index]

    let private roleColor (palette: TerminalPalette) role =
        match role with
        | StatusRole.Primary -> palette.Foreground
        | StatusRole.Accent -> palette.Accent
        | StatusRole.Secondary -> palette.Muted
        | StatusRole.Attention -> palette.Attention
        | StatusRole.Error -> palette.Error

    /// Active or retained child Sessions belonging to the selected Session, ordered deterministically.
    let childSessions (state: ClientSnapshot) =
        let conversation = ClientState.conversation state

        match conversation.session with
        | Some currentId ->
            state.sessions
            |> Map.toList
            |> List.map snd
            |> List.filter (fun s -> s.parent = Some currentId && s.state <> SessionRunState.Ended)
            |> List.sortBy (fun s -> s.selector, s.session)
        | None -> []

    let topRibbonSpans (palette: TerminalPalette) columns (state: ClientSnapshot) =
        let columns = max 1 columns
        let abbreviate = abbreviateWithSymbols false
        let sep = " · "
        let arrow = " › "
        let conversation = ClientState.conversation state
        let session = selected state
        let showEmblem = columns >= 28
        let emblem = "◇ "
        let emblemWidth = if showEmblem then TextWidth.measure emblem else 0
        let contentColumns = max 1 (columns - emblemWidth)

        let breadcrumb =
            let selfLabel = identity (max 8 (min 28 (contentColumns / 4))) state

            match session |> Option.bind _.parent with
            | Some parentId ->
                let parentLabel =
                    state.sessions.TryFind parentId
                    |> Option.bind _.title
                    |> Option.map singleLine
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    |> Option.map (abbreviate 14)
                    |> Option.defaultValue ("#" + shortId state parentId)

                abbreviate (max 12 (min 36 (contentColumns / 3))) (parentLabel + arrow + selfLabel)
            | None -> selfLabel

        let childCount = (childSessions state).Length

        let exceptionBadge =
            if not state.connected then
                Some(StatusRole.Attention, if columns < 40 then "Offline" else "Disconnected")
            else
                match session with
                | Some value when value.state = SessionRunState.Failed -> Some(StatusRole.Error, "Failed")
                | Some value when value.state = SessionRunState.Paused -> Some(StatusRole.Attention, "Paused")
                | Some value when value.state = SessionRunState.Stopped -> Some(StatusRole.Attention, "Stopped")
                | Some value when value.state = SessionRunState.Blocked || not value.blocked_calls.IsEmpty ->
                    Some(StatusRole.Attention, "Blocked")
                | Some value when value.state = SessionRunState.Ended -> Some(StatusRole.Secondary, "Ended")
                | None when conversation.session.IsSome -> Some(StatusRole.Attention, "Unavailable")
                | _ -> None

        let goalBadge =
            session
            |> Option.bind _.goal
            |> Option.map (fun goal ->
                let role =
                    match goal.state with
                    | GoalRunState.Active
                    | GoalRunState.Verifying -> StatusRole.Accent
                    | GoalRunState.Waiting -> StatusRole.Attention
                    | GoalRunState.Failed -> StatusRole.Error
                    | GoalRunState.Completed
                    | GoalRunState.Cancelled
                    | GoalRunState.Other _ -> StatusRole.Secondary

                role, "◎ " + abbreviate (max 10 (min 36 (columns / 3))) (singleLine goal.objective))

        let childrenBadge =
            if childCount > 0 then
                let suffix =
                    if contentColumns >= 88 then
                        if childCount = 1 then " subagent" else " subagents"
                    else
                        ""

                Some(StatusRole.Accent, "◈ " + string<int> childCount + suffix)
            else
                None

        let gitText =
            ClientState.gitBranch state
            |> Option.map (fun branch -> "⌥ " + abbreviate (min 18 (max 6 (contentColumns / 6))) (singleLine branch))

        let dirLimit = min 24 (max 8 (contentColumns / 5))
        let dirText = directory false dirLimit conversation.workdir

        let hostText =
            state.host
            |> Option.map (fun host ->
                match host.mode with
                | HostMode.Standalone -> "Standalone"
                | HostMode.Shared -> "Shared")

        let rightCandidates =
            [ if dirText <> "" then
                  0, (StatusRole.Secondary, dirText)
              match hostText with
              | Some mode -> 2, (StatusRole.Secondary, mode)
              | None -> ()
              match gitText with
              | Some branch -> 1, (StatusRole.Secondary, branch)
              | None -> () ]

        let historyBadge =
            historyProgress state
            |> Option.map (fun (failed, label, _) ->
                (if failed then
                     StatusRole.Attention
                 else
                     StatusRole.Secondary),
                label)

        let leftSegments =
            [ yield StatusRole.Primary, breadcrumb
              match exceptionBadge with
              | Some badge -> yield badge
              | None -> ()
              match historyBadge with
              | Some badge -> yield badge
              | None -> ()
              match goalBadge with
              | Some badge -> yield badge
              | None -> ()
              match childrenBadge with
              | Some badge -> yield badge
              | None -> () ]

        let renderList segments =
            let mutable used = 0
            let acc = ResizeArray<StatusRole * string>()

            for role, text in segments do
                let sepWidth = if used = 0 then 0 else TextWidth.measure sep
                let room = contentColumns - used - sepWidth
                let width = TextWidth.measure text

                if room >= 3 then
                    let fitted = if width <= room then text else abbreviate room text

                    if fitted <> "" then
                        if used > 0 then
                            acc.Add(StatusRole.Secondary, sep)
                            used <- used + sepWidth

                        acc.Add(role, fitted)
                        used <- used + TextWidth.measure fitted

            List.ofSeq acc, used

        let leftOut, leftUsed = renderList leftSegments

        let rightRoom = contentColumns - leftUsed - 2

        let rightOut, rightUsed =
            if rightRoom < 6 || rightCandidates.IsEmpty then
                [], 0
            else
                let mutable used = 0
                let chosen = ResizeArray<int * (StatusRole * string)>()

                for order, (role, text) in rightCandidates do
                    let sepWidth = if chosen.Count = 0 then 0 else TextWidth.measure sep
                    let w = TextWidth.measure text

                    if used + sepWidth + w <= rightRoom then
                        used <- used + sepWidth + w
                        chosen.Add(order, (role, text))

                if chosen.Count = 0 then
                    match rightCandidates with
                    | (order, (role, text)) :: _ ->
                        let fitted = abbreviate rightRoom text

                        if fitted <> "" then
                            chosen.Add(order, (role, fitted))
                            used <- TextWidth.measure fitted
                    | [] -> ()

                let ordered = chosen |> Seq.sortBy fst |> Seq.map snd |> Seq.toList

                let withSeparators =
                    ordered
                    |> List.mapi (fun idx item ->
                        if idx = 0 then
                            [ item ]
                        else
                            [ StatusRole.Secondary, sep; item ])
                    |> List.concat

                withSeparators, used

        let combined =
            let core =
                if rightUsed > 0 then
                    let gap = max 1 (contentColumns - leftUsed - rightUsed)
                    leftOut @ [ StatusRole.Secondary, String(' ', gap) ] @ rightOut
                else
                    leftOut

            if showEmblem then
                (StatusRole.Accent, emblem) :: core
            else
                core

        combined
        |> List.map (fun (role, text) -> Ui.span text (TerminalTheme.foreground (roleColor palette role)))

    let horizonSpans (palette: TerminalPalette) columns (pulseFrame: int) (showActivity: bool) (state: ClientSnapshot) =
        let columns = max 1 columns
        let sep = " · "
        let conversation = ClientState.conversation state
        let session = selected state

        let ratioOpt =
            session
            |> Option.bind (fun value ->
                match value.context.estimated_tokens with
                | Some estimated when value.context.window_tokens > 0L ->
                    Some(Math.Clamp(float estimated / float value.context.window_tokens, 0.0, 1.0))
                | _ -> None)

        let gaugeRole =
            match ratioOpt with
            | Some r when r >= 0.95 -> StatusRole.Error
            | Some r when r >= 0.85 -> StatusRole.Attention
            | Some r when r >= 0.70 -> StatusRole.Accent
            | _ -> StatusRole.Secondary

        let pctText = ratioOpt |> Option.map (fun r -> sprintf "%.0f%%" (r * 100.0))

        let tokText =
            match session with
            | Some({ budget_limit = Some limit } as value) ->
                Some(sprintf "%s/%s tok" (formatTokens value.tokens_charged) (formatTokens limit))
            | Some value when value.tokens_charged > 0L -> Some(sprintf "%s tok" (formatTokens value.tokens_charged))
            | _ -> None

        let modelText =
            if columns >= 32 then
                let maxModelWidth = if columns >= 72 then 18 else 12

                match session with
                | Some value -> Some value.binding.model
                | None when conversation.session.IsNone -> conversation.model
                | None -> None
                |> Option.map (singleLine >> abbreviateWithSymbols false maxModelWidth)
            else
                None

        let effortText =
            if columns >= 48 then
                match session with
                | Some value -> value.binding.reasoning_effort
                | None when conversation.session.IsNone -> conversation.effort
                | None -> None
                |> Option.map (fun r -> "effort " + singleLine r |> abbreviateWithSymbols false 16)
            else
                None

        let metricRole = if ratioOpt.IsSome then gaugeRole else StatusRole.Secondary

        let buildSuffix (parts: (StatusRole * string) option list) =
            let chosen = parts |> List.choose id

            if chosen.IsEmpty then
                [], 0
            else
                let spans =
                    [ yield StatusRole.Secondary, " "
                      for i, part in chosen |> List.indexed do
                          if i > 0 then
                              yield StatusRole.Secondary, sep

                          yield part
                      if columns >= 12 then
                          yield StatusRole.Secondary, " " ]

                let width = spans |> List.sumBy (fun (_, text) -> TextWidth.measure text)
                spans, width

        let modelPart = modelText |> Option.map (fun value -> StatusRole.Accent, value)
        let effortPart = effortText |> Option.map (fun value -> StatusRole.Secondary, value)
        let pctPart = pctText |> Option.map (fun value -> metricRole, value)
        let tokPart = tokText |> Option.map (fun value -> metricRole, value)

        let suffixSegments, suffixWidth =
            let full, fullW = buildSuffix [ modelPart; effortPart; pctPart; tokPart ]

            if fullW <= columns - 4 then
                full, fullW
            else
                let withoutEffort, withoutEffortW = buildSuffix [ modelPart; pctPart; tokPart ]

                if withoutEffortW <= columns - 4 then
                    withoutEffort, withoutEffortW
                else
                    let mid, midW = buildSuffix [ pctPart; tokPart ]

                    if midW <= columns - 4 then
                        mid, midW
                    else
                        buildSuffix [ pctPart ]

        let liveActivity =
            if conversation.shellRunning.IsSome then
                Some(execution state)
            else
                activity state |> Option.map snd

        let prefixSpans, prefixWidth =
            match liveActivity with
            | Some desc when showActivity && state.connected && columns - suffixWidth >= 12 ->
                let glyph = pulseGlyph false pulseFrame
                let maxDesc = min 24 (columns - suffixWidth - 8)

                if maxDesc >= 4 then
                    let prefixPad = if columns >= 12 then " " else ""

                    let label = prefixPad + glyph + " " + abbreviateWithSymbols false maxDesc desc + " "

                    [ Ui.span label (TerminalTheme.foreground palette.Accent) ], TextWidth.measure label
                else
                    [], 0
            | _ -> [], 0

        let trackWidth = max 0 (columns - prefixWidth - suffixWidth)

        let trackSpans =
            if trackWidth >= 4 then
                let emptyChar = "─"

                match ratioOpt with
                | None ->
                    [ Ui.span (String.replicate trackWidth emptyChar) (TerminalTheme.foreground palette.Hairline) ]
                | Some r ->
                    let filled = max 0 (min trackWidth (int (Math.Round(r * float trackWidth))))
                    let fillChar = "▰"
                    let thresholdChar = "╫"

                    let thresholdIndex =
                        if trackWidth >= 8 then
                            Some(Math.Clamp(int (Math.Round(0.75 * float trackWidth)) - 1, 0, trackWidth - 1))
                        else
                            None

                    let thresholdColor =
                        if r >= 0.95 then palette.Error
                        elif r >= 0.85 then palette.Attention
                        elif r >= 0.70 then palette.SecondaryAccent
                        else palette.Muted

                    let fillColor idx =
                        if r >= 0.95 then
                            palette.Error
                        elif r >= 0.85 then
                            palette.Attention
                        elif thresholdIndex |> Option.exists (fun t -> idx >= t) then
                            palette.SecondaryAccent
                        else
                            palette.Accent

                    let acc = ResizeArray<Color * StringBuilder>()

                    let appendCell color (glyph: string) =
                        if acc.Count > 0 && fst acc[acc.Count - 1] = color then
                            (snd acc[acc.Count - 1]).Append(glyph) |> ignore
                        else
                            acc.Add(color, StringBuilder(glyph))

                    for idx = 0 to trackWidth - 1 do
                        if thresholdIndex = Some idx then
                            appendCell thresholdColor thresholdChar
                        elif idx < filled then
                            appendCell (fillColor idx) fillChar
                        else
                            appendCell palette.Hairline emptyChar

                    acc
                    |> Seq.map (fun (color, sb) -> Ui.span (sb.ToString()) (TerminalTheme.foreground color))
                    |> Seq.toList
            elif trackWidth > 0 then
                [ Ui.span (String(' ', trackWidth)) (TerminalTheme.foreground palette.Hairline) ]
            else
                []

        let suffixSpans =
            suffixSegments
            |> List.map (fun (role, text) -> Ui.span text (TerminalTheme.foreground (roleColor palette role)))

        prefixSpans @ trackSpans @ suffixSpans
