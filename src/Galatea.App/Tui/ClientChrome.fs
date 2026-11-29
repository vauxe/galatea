namespace Galatea.Tui

open System
open System.Security.Cryptography
open System.Text
open Galatea.Terminal
open Galatea.Protocol

/// Shared context for the conversation and fullscreen browsers.
module ClientChrome =
    let internal hintControl (palette: TerminalPalette) key label action =
        let label = "[" + label + "]"

        Ui.spans Clip [ [ Ui.span label (TerminalTheme.foreground palette.Accent) ] ]
        |> Ui.fixedWidth (TextWidth.measure label)
        |> Ui.fixedHeight 1
        |> Ui.key key
        |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> action ()))

    let internal frameCopyRetry palette (snapshot: ClientSnapshot) dispatch =
        match snapshot.interaction.frameCopyRetry with
        | Some(target, _) when target = snapshot.active.target ->
            Some(hintControl palette "copy.frame.retry" "Retry copy" (fun () -> dispatch ClientAction.RetryFrameCopy))
        | _ -> None

    let internal singleLine = DisplayText.sanitize false (Some ' ')

    let private prefix columns (text: string) =
        let mutable remaining = max 0 columns

        text
        |> TextWidth.clusters
        |> Seq.takeWhile (fun struct (start, length) ->
            let width = TextWidth.cluster text start length
            remaining <- remaining - width
            remaining >= 0)
        |> Seq.fold (fun _ struct (start, length) -> start + length) 0
        |> fun length -> text.Substring(0, length)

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

    let abbreviate columns text =
        let marker = "…"

        if TextWidth.measure text <= columns then text
        elif columns <= marker.Length then prefix columns marker
        else prefix (columns - marker.Length) text + marker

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

    let internal historyProgress (state: ClientSnapshot) =
        let view = ClientState.conversation state

        selected state
        |> Option.filter (fun snapshot ->
            state.connected
            && state.sessionInstance = Some snapshot.instance
            && ClientState.missingHead snapshot state)
        |> Option.map (fun _ ->
            if view.historyRequest.IsSome then
                false, "Syncing", "Loading saved messages."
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

    [<RequireQualifiedAccess>]
    type ActivityState =
        | Working
        | WaitingForModel
        | Shell of stopping: bool
        | Tool of string
        | Channel of int

    type Activity =
        { id: string
          state: ActivityState
          additional: int }

        member this.description =
            let description =
                match this.state with
                | ActivityState.Working -> "Working"
                | ActivityState.WaitingForModel -> "Waiting for model"
                | ActivityState.Shell true -> "Stopping shell"
                | ActivityState.Shell false -> "Running local shell"
                | ActivityState.Tool name -> "Running " + singleLine name
                | ActivityState.Channel count -> sprintf "%d working" count

            description
            + (if this.additional > 0 then
                   sprintf " (+%d)" this.additional
               else
                   "")

    /// The activity identity changes only when the observed work changes, not on each delta.
    let private sessionActivity (state: ClientSnapshot) =
        let view = ClientState.conversation state

        match view.shellRunning with
        | Some id ->
            Some
                { id = "shell:" + id
                  state = ActivityState.Shell view.shellPending
                  additional = 0 }
        | None ->
            let active =
                view.session
                |> Option.map (fun session -> ClientState.activeCalls session state)
                |> Option.defaultValue []
                |> Seq.filter (fun call -> call.state = CallRunState.Running)
                |> Seq.sortBy (fun call -> call.sequence, call.call)
                |> Seq.toList

            match active with
            | call :: _ ->
                Some
                    { id = call.call
                      state =
                        if call.target.isModel then
                            ActivityState.WaitingForModel
                        else
                            ActivityState.Tool call.target.name
                      additional = active.Length - 1 }
            | [] ->
                match selected state with
                | Some session when session.state = SessionRunState.Running ->
                    Some
                        { id = "session:" + session.session
                          state = ActivityState.Working
                          additional = 0 }
                | _ -> None

    /// Keep the last path component recognizable without claiming the shortened value is exact.
    let directory columns (path: string) =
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
            let marker = "…/"

            if TextWidth.measure (marker + basename) <= columns then
                marker + basename
            elif columns <= TextWidth.measure marker then
                prefix columns marker
            else
                marker + suffix (columns - TextWidth.measure marker) basename

    let activity (state: ClientSnapshot) =
        match state.activeChannel with
        | Some view ->
            match ClientState.runningChannelMembers state with
            | [] -> None
            | running ->
                Some
                    { id = view.snapshot.channel_id
                      state = ActivityState.Channel running.Length
                      additional = 0 }
        | None -> sessionActivity state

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

    let pulseGlyph (pulseFrame: int) =
        let frames = [| "⠋"; "⠙"; "⠹"; "⠸"; "⠼"; "⠴"; "⠦"; "⠧"; "⠇"; "⠏" |]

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
            |> List.filter (fun s -> s.parent = Some currentId && s.state <> SessionRunState.Closed)
            |> List.sortBy (fun s -> s.selector, s.session)
        | None -> []

    let workspaceParts columns (state: ClientSnapshot) =
        let path = singleLine (ClientState.conversation state).workdir
        let trimmed = path.TrimEnd('/', '\\')
        let index = trimmed.LastIndexOfAny [| '/'; '\\' |]
        let folder = if trimmed = "" then path else trimmed.Substring(index + 1)

        let branch =
            ClientState.gitBranch state
            |> Option.map (singleLine >> abbreviate (min 16 (max 5 (columns / 6))) >> (+) "⌥ ")

        abbreviate (min 18 (max 6 (columns / 5))) folder, branch

    let workspaceLabel columns state =
        let folder, branch = workspaceParts columns state
        folder :: Option.toList branch |> List.filter ((<>) "") |> String.concat " · "

    let permissionLabel state =
        match ClientState.permissionMode None state with
        | SessionPermissionMode.Bypass -> "bypass permissions"
        | mode -> mode.key

    let newLinesLabel (reader: TranscriptState) =
        sprintf "↓ %d new lines · End" reader.LinesBelow

    let internal latestLabel pulse (reader: TranscriptState) (state: ClientSnapshot) =
        let label = newLinesLabel reader

        let running =
            match activity state with
            | Some { state = ActivityState.Shell _ } -> true
            | Some _ -> state.connected
            | None -> false

        if running then pulseGlyph pulse + " " + label else label

    let internal transcriptTip (reader: TranscriptState) (state: ClientSnapshot) =
        let view = ClientState.conversation state

        if
            not state.connected
            || not reader.Follow
            || state.activeChannel.IsSome
            || view.shellMode
        then
            None
        else
            let step =
                selected state
                |> Option.map (fun session ->
                    session,
                    (state.records.TryFind session.session
                     |> Option.map _.step
                     |> Option.defaultValue ModelStep.Inactive))

            let hasProse =
                step
                |> Option.exists (function
                    | session, ModelStep.Streaming after ->
                        let id = "stream:" + RecordProjection.turnAfter session.session after
                        reader.Entry id |> Option.exists (fun entry -> entry.text <> "")
                    | _, ModelStep.Inactive -> false)

            match step with
            | _ when hasProse -> None
            | _ when reader.Entries |> List.exists TranscriptPresentation.isSpinning -> Some "Working…"
            | Some(session, step) when
                session.state = SessionRunState.Running
                && (session.stepping || step <> ModelStep.Inactive)
                && not (
                    ClientState.activeCalls session.session state
                    |> List.exists (fun call -> not call.target.isModel && call.state = CallRunState.Running)
                )
                ->
                let upstream =
                    state.turnTimings.TryFind session.session
                    |> Option.exists (fun timing -> state.nowMs - timing.stepStartedMs >= 12000L)

                if upstream then
                    let provider = session.binding.provider |> Option.defaultValue "upstream"
                    Some("Waiting on " + singleLine provider + "…")
                else
                    Some "Waiting for model…"
            | _ -> None

    let internal conversationLayout (state: ClientSnapshot) width height reader =
        ConversationView.layout state.activeChannel.IsNone (transcriptTip reader state).IsSome width height reader

    let internal horizonSegments (palette: TerminalPalette) columns (pulseFrame: int) (state: ClientSnapshot) =
        let columns = max 0 columns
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

        let pctText = ratioOpt |> Option.map (fun r -> sprintf "%3.0f%%" (r * 100.0))

        let contextTokens =
            session
            |> Option.bind (fun value ->
                match value.context.estimated_tokens with
                | Some estimated when value.context.window_tokens > 0L ->
                    Some(formatTokens estimated + "/" + formatTokens value.context.window_tokens)
                | _ -> None)

        let chargedTokens =
            session
            |> Option.bind (fun value ->
                let budget =
                    ClientState.budgetOwner value state
                    |> Option.bind (fun root ->
                        root.budget_limit |> Option.map (fun limit -> root.tokens_charged, limit))

                match budget with
                | Some(spent, limit) -> Some(sprintf "%6s/%6s tok" (formatTokens spent) (formatTokens limit))
                | None when value.tokens_charged > 0L -> Some(sprintf "%6s tok" (formatTokens value.tokens_charged))
                | None -> None)

        let modelText =
            match session with
            | Some value -> Some value.binding.model
            | None -> conversation.model
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.map (singleLine >> abbreviate (min 18 (max 8 (columns / 4))))

        let effortText =
            match session with
            | Some value -> value.binding.reasoning_effort
            | None -> conversation.effort
            |> Option.map (fun value -> abbreviate 16 (singleLine value))

        let sessionBadge =
            match session with
            | Some value when value.state = SessionRunState.Closed -> Some(StatusRole.Secondary, "Closed")
            | None when conversation.session.IsSome -> Some(StatusRole.Attention, "Unavailable")
            | _ -> None

        let activeChildren =
            childSessions state
            |> List.filter (fun child -> child.state = SessionRunState.Running || child.state = SessionRunState.Waiting)
            |> List.length

        let title =
            session
            |> Option.bind _.title
            |> Option.map (singleLine >> fun value -> value.Trim())
            |> Option.filter (fun value -> value <> "" && value <> "New session" && value <> "New conversation")
            |> Option.map (abbreviate 16)

        let badgeParts =
            [ if ClientState.permissionMode None state = SessionPermissionMode.Plan then
                  StatusRole.Attention, "Plan · read-only"
              if not state.connected then
                  StatusRole.Attention, "Offline"
              if
                  ClientState.hasQuestions state
                  || (session |> Option.exists (fun s -> s.state = SessionRunState.Waiting))
              then
                  StatusRole.Attention, "Waiting for you"
              yield! Option.toList sessionBadge ]

        let supportingParts =
            [ if activeChildren > 0 then
                  StatusRole.Accent,
                  sprintf "◈ %d %s" activeChildren (if activeChildren = 1 then "subagent" else "subagents")
              match historyProgress state with
              | Some(failed, label, _) ->
                  (if failed then
                       StatusRole.Attention
                   else
                       StatusRole.Secondary),
                  label
              | None -> ()
              if contextTokens.IsSome then
                  for text in Option.toList chargedTokens do
                      StatusRole.Secondary, text ]

        let model = Some("horizon.model", ClientAction.OpenModelSettings)
        let context = Some("horizon.context", ClientAction.OpenPanel PanelKind.Context)

        let metricParts =
            [ for text in Option.toList modelText do
                  0, StatusRole.Accent, text, model
              for text in Option.toList effortText do
                  1, StatusRole.Secondary, text, None
              for text in Option.toList pctText do
                  2, gaugeRole, text, context
              for text in Option.toList (contextTokens |> Option.orElse chargedTokens) do
                  3, gaugeRole, text, context ]

        let reader = state.interaction.reader state.readerKey

        let landmark =
            if reader.Follow then
                None
            else
                Some(latestLabel pulseFrame reader state)

        let suffixSegments, suffixWidth =
            let candidates =
                // Keep status and usage visible first when the labels compete for space.
                [ yield! badgeParts |> List.mapi (fun index (role, text) -> index + 4, role, text, None)
                  yield!
                      metricParts
                      |> List.sortBy (fun (index, _, _, _) ->
                          match index with
                          | 0 -> 0
                          | 2 -> 1
                          | 1 -> 2
                          | _ -> 3)
                  yield!
                      supportingParts
                      |> List.mapi (fun index (role, text) -> index + 8, role, text, None)
                  if columns >= 60 then
                      yield!
                          title
                          |> Option.map (fun text -> 11, StatusRole.Primary, text, None)
                          |> Option.toList ]

            let fitted, width =
                (([], 0), candidates)
                ||> List.fold (fun (parts, used) (index, role, text, action) ->
                    let added = TextWidth.measure text + (if used = 0 then 2 else TextWidth.measure sep)

                    if
                        used + added
                        <= columns
                           - (landmark
                              |> Option.map (fun label -> min (TextWidth.measure label + 2) (max 0 (columns - 12)))
                              |> Option.defaultValue 0)
                    then
                        (index, (role, text, action)) :: parts, used + added
                    else
                        parts, used)

            if fitted.IsEmpty then
                [], 0
            else
                let ordered = fitted |> List.sortBy fst |> List.map snd

                [ yield StatusRole.Secondary, " ", None
                  for index, part in List.indexed ordered do
                      if index > 0 then
                          yield StatusRole.Secondary, sep, None

                      yield part
                  yield StatusRole.Secondary, " ", None ],
                width

        let prefixSpans, prefixWidth =
            match landmark with
            | Some label when columns - suffixWidth >= 8 ->
                let label = " " + abbreviate (columns - suffixWidth - 2) label + " "
                [ Ui.span label (TerminalTheme.foreground palette.Accent) ], TextWidth.measure label
            | _ -> [], 0

        let trackWidth = max 0 (columns - prefixWidth - suffixWidth)

        let trackSpans =
            if trackWidth >= 4 then
                let emptyChar = "─"

                match ratioOpt with
                | None ->
                    [ Ui.decoration
                          (String.replicate trackWidth emptyChar)
                          (TerminalTheme.foreground palette.ComposerBorder) ]
                | Some r ->
                    let filled = max 0 (min trackWidth (int (Math.Round(r * float trackWidth))))
                    let fillChar = "▰"

                    // The window is the input budget before automatic compaction, so a full track means compaction.
                    let fillColor =
                        if r >= 0.95 then palette.Error
                        elif r >= 0.85 then palette.Attention
                        else palette.Accent

                    let acc = ResizeArray<Color * StringBuilder>()

                    let appendCell color (glyph: string) =
                        if acc.Count > 0 && fst acc[acc.Count - 1] = color then
                            (snd acc[acc.Count - 1]).Append(glyph) |> ignore
                        else
                            acc.Add(color, StringBuilder(glyph))

                    for idx = 0 to trackWidth - 1 do
                        if idx < filled then
                            appendCell fillColor fillChar
                        else
                            appendCell palette.ComposerBorder emptyChar

                    acc
                    |> Seq.map (fun (color, sb) -> Ui.decoration (sb.ToString()) (TerminalTheme.foreground color))
                    |> Seq.toList
            elif trackWidth > 0 then
                [ Ui.decoration (String.replicate trackWidth "─") (TerminalTheme.foreground palette.ComposerBorder) ]
            else
                []

        let suffixSpans =
            let rec controls =
                function
                | (role, pct, action) :: (sepRole, separator, None) :: (tokRole, tokens, next) :: rest when
                    action = context && action = next
                    ->
                    ([ Ui.span pct (TerminalTheme.foreground (roleColor palette role))
                       Ui.span separator (TerminalTheme.foreground (roleColor palette sepRole))
                       Ui.span tokens (TerminalTheme.foreground (roleColor palette tokRole)) ],
                     action)
                    :: controls rest
                | (role, text, action) :: rest ->
                    ([ Ui.span text (TerminalTheme.foreground (roleColor palette role)) ], action)
                    :: controls rest
                | [] -> []

            controls suffixSegments

        [ if not prefixSpans.IsEmpty then
              prefixSpans,
              (if reader.Follow then
                   None
               else
                   Some("horizon.latest", ClientAction.JumpToLatest))
          if not trackSpans.IsEmpty then
              trackSpans, None
          yield! suffixSpans ]

    let horizonSpans palette columns pulseFrame state =
        horizonSegments palette columns pulseFrame state |> List.collect fst
