namespace Galatea.Tui

open Galatea.Core
open System
open System.Security.Cryptography
open System.Text
open Galatea.Terminal
open Galatea.Protocol

type TerminalLayout =
    {
        composerRows: int
        composerGapRows: int
        attachmentRows: int
        todoRows: int
        shortcutRows: int
        supportingRows: int
        minimumRows: int
        workRows: int
    }

module TerminalLayout =
    let isDockedGate (page: PanelPage) =
        match page.surface with
        | PanelSurface.Dock _ -> true
        | _ -> false

    let isBottomSheet (page: PanelPage) = page.surface = PanelSurface.Sheet

    let hasDrawer (panel: ClientPanel option) =
        panel
        |> Option.exists (fun panel -> panel.state.meta.transcriptOverlay = TranscriptOverlay.Cover)

    let sheetHeight available =
        let available = max 0 available
        min available (max 12 (available * 3 / 4))

    let pmxBackdropActive columns rows =
        columns >= 20
        && rows >= 6
        && Galatea.Avatar.WorkerProtocol.validDimensions columns rows

    let shortcutColumns columns =
        if columns >= 105 then 3
        elif columns >= 68 then 2
        else 1

    let calculate rows draftRows =
        let supportingRows = if rows >= 7 then 1 else 0
        let composerGapRows = if rows >= 6 then 1 else 0
        let available = max 0 (rows - supportingRows - composerGapRows)

        let composerRows = max 1 (min (min 6 draftRows) (available - 4))
        let workRows = max 0 (available - composerRows)

        {
            composerRows = composerRows
            composerGapRows = composerGapRows
            attachmentRows = 0
            todoRows = 0
            shortcutRows = 0
            supportingRows = supportingRows
            minimumRows = 5
            workRows = workRows
        }

/// Shared context for the conversation and fullscreen browsers.
module ClientChrome =
    let internal hintControl (palette: TerminalPalette) key label action =
        let style =
            TerminalTheme.foreground palette.KeycapForeground
            |> Style.withBackground palette.KeycapBackground

        Ui.inlineClickButton style ("[" + label + "]") action |> Ui.key key

    let internal clickChip color key label action =
        Ui.inlineClickButton (TerminalTheme.foreground color) ("[" + label + "]") action
        |> Ui.key key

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
        let candidates = state.sessions.details |> Seq.map _.session |> List.ofSeq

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
        | None ->
            conversation.setup.title
            |> Option.map singleLine
            |> Option.defaultValue "New conversation"
            |> abbreviate columns
        | Some id ->
            let title = state.sessions.detail id |> Option.bind _.title |> Option.map singleLine

            let label = title |> Option.defaultValue ("#" + shortId state id)

            let duplicate =
                title
                |> Option.exists (fun title ->
                    state.sessions.details
                    |> Seq.exists (fun session ->
                        session.session <> id && session.title |> Option.map singleLine = Some title))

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
        (ClientState.conversation state).session |> Option.bind state.sessions.detail

    let internal waitingForInput (state: ClientSnapshot) =
        let sessionWaiting sid =
            (state.sessions.detail sid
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
        selected state
        |> Option.filter (fun snapshot ->
            state.connected
            && state.hostInstance = Some snapshot.instance
            && ClientState.missingHead snapshot state)
        |> Option.map (fun _ ->
            if (ClientRequests.historyRead state.selected state).IsSome then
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
                | ActivityState.Group count -> $"{count} working"

            description + (if this.additional > 0 then $" (+{this.additional})" else "")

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
            $"{scaled:F1}k"
        elif n < 1_000_000L then
            $"{(Math.Round(float n / 1000.0)):F0}k"
        else
            $"{(Math.Round(float n / 100_000.0) / 10.0):F1}M"

    let private pulseFrames = [| "⠋"; "⠙"; "⠹"; "⠸"; "⠼"; "⠴"; "⠦"; "⠧"; "⠇"; "⠏" |]

    let pulseGlyph (pulseFrame: int) =
        let count = pulseFrames.Length
        let index = ((pulseFrame % count) + count) % count
        pulseFrames[index]

    /// Active direct children, ordered deterministically.
    let childSessions (state: ClientSnapshot) =
        let conversation = ClientState.conversation state

        match conversation.session with
        | Some currentId ->
            state.sessions.details
            |> Seq.toList
            |> List.filter (fun s ->
                s.parent = Some currentId
                && (s.state = SessionRunState.Running || s.state = SessionRunState.Waiting))
            |> List.sortBy (fun s -> s.selector, s.session)
        | None -> []

    let workspaceParts columns (state: ClientSnapshot) =
        let path = singleLine ((ClientState.conversation state).Workdir(state.sessions))
        let trimmed = path.TrimEnd('/', '\\')
        let index = trimmed.LastIndexOfAny [| '/'; '\\' |]
        let folder = if trimmed = "" then path else trimmed.Substring(index + 1)

        let branch =
            ClientState.gitBranch state
            |> Option.map (singleLine >> abbreviate (max 5 (columns / 6)) >> (+) "⌥ ")

        abbreviate (max 6 (columns / 5)) folder, branch

    let workspaceLabel columns state =
        let folder, branch = workspaceParts columns state
        folder :: Option.toList branch |> List.filter ((<>) "") |> String.concat " · "

    let permissionStyle (palette: TerminalPalette) mode =
        let color =
            match mode with
            | PermissionMode.Default -> palette.Accent
            | PermissionMode.Plan -> palette.Attention
            | PermissionMode.Bypass -> palette.Error

        mode.key, color

    let permissionLabel (state: ClientSnapshot) =
        let loading =
            state.panel
            |> Option.exists (fun panel ->
                state.pending
                |> Map.exists (fun _ pending ->
                    match pending.context with
                    | RequestContext.StartProfile _
                    | RequestContext.SelectProfile -> PanelRouter.matchesRequest pending panel
                    | _ -> false))

        if loading then
            "Loading profile…"
        else
            (ClientState.permissionMode None state).key
            + " · "
            + (ClientState.escalation None state).key

    let internal latestSpins state =
        match activity state with
        | Some { state = ActivityState.Shell _ } -> true
        | Some _ -> state.connected
        | None -> false

    let internal latestLabel pulse (reader: TranscriptState) (state: ClientSnapshot) =
        let label = $"↓ {reader.LinesBelow} new lines"

        let label =
            if
                (ClientState.composerEditor state).Length = 0
                || state.focusOrigin.region = FocusRegion.Conversation
            then
                label + " · End"
            else
                label

        if latestSpins state then
            pulseGlyph pulse + " " + label
        else
            label
