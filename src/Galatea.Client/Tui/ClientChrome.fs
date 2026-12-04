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

        Ui.spans
            Clip
            [
                [
                    Ui.span
                        label
                        (TerminalTheme.foreground palette.KeycapForeground
                         |> Style.withBackground palette.KeycapBackground)
                ]
            ]
        |> Ui.fixedWidth (TextWidth.measure label)
        |> Ui.fixedHeight 1
        |> Ui.key key
        |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> action ()))

    let internal clickChip color key label action =
        let label = "[" + label + "]"

        Ui.spans Clip [ [ Ui.span label (TerminalTheme.foreground color) ] ]
        |> Ui.key key
        |> Ui.fixedWidth (TextWidth.measure label)
        |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> action ()))

    let internal fitRow width (controls: Element list) =
        controls
        |> List.scan (fun (used, _) item -> used + UiMeasure.width item, Some item) (0, None)
        |> List.takeWhile (fun (used, _) -> used <= width)
        |> List.choose snd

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

    let internal waitingForInput (state: ClientSnapshot) =
        let sessionWaiting sid =
            (state.sessions.TryFind sid
             |> Option.exists (fun session -> session.state = SessionRunState.Waiting))
            || (ClientState.activeCalls sid state
                |> List.exists (fun call -> call.state = CallRunState.Blocked))

        ClientState.hasQuestions state
        || (match state.activeGroup with
            | Some group ->
                group.snapshot.members
                |> List.exists (fun member_ ->
                    member_.turn_active = Some true
                    && (member_.state = Some SessionRunState.Waiting
                        || sessionWaiting member_.session_id))
            | None -> (ClientState.conversation state).session |> Option.exists sessionWaiting)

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
            if ClientState.hasPendingCancel state.selected state then
                "Stopping"
            else
                snapshot
                |> Option.map _.state.key
                |> Option.defaultValue (
                    if (ClientState.conversation state).session.IsSome then
                        if ClientState.hasPendingMetadata (Some state.selected) state then
                            "Loading…"
                        else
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
        | Stopping
        | Working
        | WaitingForModel
        | Shell of stopping: bool
        | Tool of string
        | Group of int

    type Activity =
        {
            id: string
            state: ActivityState
            additional: int
        }

        member this.description =
            let description =
                match this.state with
                | ActivityState.Stopping -> "Stopping"
                | ActivityState.Working -> "Working"
                | ActivityState.WaitingForModel -> "Waiting for model"
                | ActivityState.Shell true -> "Stopping shell"
                | ActivityState.Shell false -> "Running local shell"
                | ActivityState.Tool name -> "Running " + singleLine name
                | ActivityState.Group count -> sprintf "%d working" count

            description
            + (if this.additional > 0 then
                   sprintf " (+%d)" this.additional
               else
                   "")

    /// The activity identity changes only when the observed work changes, not on each delta.
    let private sessionActivity (state: ClientSnapshot) =
        let view = ClientState.conversation state

        match view.shellRunning with
        | _ when ClientState.hasPendingCancel state.selected state ->
            Some
                {
                    id = "stop:" + state.selected
                    state = ActivityState.Stopping
                    additional = 0
                }
        | Some id ->
            Some
                {
                    id = "shell:" + id
                    state = ActivityState.Shell view.shellPending
                    additional = 0
                }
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
                    {
                        id = call.call
                        state =
                            if call.target.isModel then
                                ActivityState.WaitingForModel
                            else
                                ActivityState.Tool call.target.name
                        additional = active.Length - 1
                    }
            | [] ->
                match selected state with
                | Some session when session.state = SessionRunState.Running ->
                    Some
                        {
                            id = "session:" + session.session
                            state = ActivityState.Working
                            additional = 0
                        }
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
        match state.activeGroup with
        | Some view ->
            match ClientState.runningGroupMembers view with
            | 0 -> None
            | running ->
                Some
                    {
                        id = view.snapshot.group_id
                        state = ActivityState.Group running
                        additional = 0
                    }
        | None -> sessionActivity state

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

    /// Active direct children, ordered deterministically.
    let childSessions (state: ClientSnapshot) =
        let conversation = ClientState.conversation state

        match conversation.session with
        | Some currentId ->
            state.sessions
            |> Map.toList
            |> List.map snd
            |> List.filter (fun s ->
                s.parent = Some currentId
                && (s.state = SessionRunState.Running || s.state = SessionRunState.Waiting))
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

    let permissionStyle (palette: TerminalPalette) mode =
        match mode with
        | SessionPermissionMode.Auto -> "auto", palette.Accent
        | SessionPermissionMode.Ask -> "ask", palette.SecondaryAccent
        | SessionPermissionMode.Plan -> "plan", palette.Attention
        | SessionPermissionMode.Bypass -> "bypass", palette.Error

    let permissionLabel state =
        (ClientState.permissionMode None state).key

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
