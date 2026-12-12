namespace Galatea.Tui

open Galatea.Core
open System
open System.IO
open Galatea.Protocol

module internal ClientExtraDirs =
    open ClientConversations
    open ClientRequests
    open ClientSnapshot
    open ClientState

    let reconnectReason = "Reconnect before adding an extra directory."

    let private missingDetailReason =
        "Wait for Session details before adding an extra directory."

    let private changedReason =
        "The working directory or Session changed. Run /add-dir again."

    let private detailReason (detail: SessionDetail) =
        if detail.parent.IsSome || detail.root <> detail.session then
            Some "Extra directories can only be added to a root Session."
        elif detail.state = SessionRunState.Closed then
            Some "This Session has ended."
        else
            match detail.workspace with
            | WorkspaceSnapshot.None -> Some "Extra directories require a working directory."
            | WorkspaceSnapshot.Worktree(_, _, _, _, _, _, WorkspaceAccess.ReadOnly) ->
                Some "Blind review Sessions cannot mount extra directories."
            | _ -> None

    let reason (state: ClientSnapshot) =
        let view = conversation state

        match state.active, view.session with
        | ActiveSurface.Group _, _ -> Some "Open a Session before adding an extra directory."
        | ActiveSurface.Session _, _ when shellMode state ->
            Some "Leave local shell mode before adding an extra directory."
        | _, _ when state.interaction.extraDirectoryRead.IsSome -> Some "An extra directory is still resolving."
        | ActiveSurface.Session target, None when ClientDrafts.creatingSession target state ->
            Some "Wait for the first message to be confirmed before adding a directory."
        | _, None -> None
        | _, Some session ->
            match state.sessions.detail session with
            | None -> Some missingDetailReason
            | Some _ when state.connected && not (state.sessions.confirmed session) -> Some missingDetailReason
            | Some detail ->
                detailReason detail
                |> Option.orElseWith (fun () ->
                    if not state.connected then
                        Some reconnectReason
                    elif
                        state.pending
                        |> Map.exists (fun _ pending ->
                            match pending.context, pending.request with
                            | RequestContext.AddDirectory _, Request.Control(_, ControlRequest.Bind(source, _)) ->
                                source = session
                            | _ -> false)
                    then
                        Some "An extra directory change is still pending for this Session."
                    else
                        None)

    let private fail target text (state: ClientSnapshot) =
        { state with
            feedback = localFeedbackFor target ClientOperation.ExtraDirectories text state
        },
        []

    let private describe (directory: ExtraDir) =
        let path = directory.path

        let access =
            if directory.access = WorkspaceAccess.ReadOnly then
                "read-only"
            else
                "read-write"

        $"{path} ({access})"

    let private confirmed target directory (state: ClientSnapshot) =
        if state.active = ActiveSurface.Session target then
            resolveLocal ClientOperation.ExtraDirectories state
            |> confirm ("Added extra directory · " + describe directory)
        else
            state

    let accepted target session directory (state: ClientSnapshot) =
        let bound =
            (state.conversations.TryFind target |> Option.bind _.session) = Some session

        let next = if bound then confirmed target directory state else state

        match next.sessions.detail session with
        | Some detail when next.sessions.confirmed session && List.contains directory detail.extra_dirs -> next, []
        | _ ->
            let next =
                { next with
                    sessions = next.sessions.invalidate session
                }

            if bound && not (hasPendingMetadata (Some target) next) then
                requestSessionMetadata false target session next
            else
                next, []

    let private append (primary: string option) (directories: ExtraDir list) (directory: ExtraDir) =
        let path = directory.path

        if primary |> Option.exists (Path.TrimEndingDirectorySeparator >> (=) path) then
            Error $"{path} is the working directory."
        else
            match directories |> List.tryFind (fun existing -> existing.path = directory.path) with
            | Some existing -> Error("Extra directory already added · " + describe existing)
            | None when directories.Length >= ClientLimits.maxExtraDirs ->
                Error $"A Session can have up to {ClientLimits.maxExtraDirs} extra directories."
            | None -> Ok(directories @ [ directory ])

    let start (argument: string) (state: ClientSnapshot) =
        match reason state with
        | Some text -> fail state.active.target text state
        | None ->
            let argument = argument.Trim()

            let readOnly =
                argument = "--ro"
                || (argument.StartsWith("--ro", StringComparison.Ordinal)
                    && argument.Length > 4
                    && Char.IsWhiteSpace argument[4])

            let path =
                if readOnly then
                    argument.Substring(4).TrimStart()
                else
                    argument

            if path = "" then
                fail state.selected "Usage /add-dir [--ro] <path>" state
            else
                let id, next = requestId state
                let view = conversation state
                let workdir = view.Workdir(state.sessions)

                let read =
                    {
                        id = id
                        target = state.selected
                        session = view.session
                        workdir = workdir
                    }

                let access =
                    if readOnly then
                        WorkspaceAccess.ReadOnly
                    else
                        WorkspaceAccess.ReadWrite

                next
                |> withInteraction (fun interaction ->
                    { interaction with
                        extraDirectoryRead = Some read
                    }),
                [ ClientEffect.ResolveExtraDirectory(id, workdir, path, access) ]

    let private bind target (detail: SessionDetail) directory (state: ClientSnapshot) =
        match detailReason detail with
        | Some text -> fail target text state
        | None ->
            match append (WorkspaceSnapshot.directory detail.workspace) detail.extra_dirs directory with
            | Error text -> fail target text state
            | Ok dirs ->
                let id, next = requestId state

                let binding =
                    { BindingRequest.empty with
                        extra_dirs = Some dirs
                    }

                sendAs
                    target
                    None
                    (RequestContext.AddDirectory directory)
                    (Request.Control(id, ControlRequest.Bind(detail.session, binding)))
                    next

    let resolved id outcome (state: ClientSnapshot) =
        match state.interaction.extraDirectoryRead with
        | Some read when read.id = id ->
            let next =
                state
                |> withInteraction (fun interaction ->
                    { interaction with
                        extraDirectoryRead = None
                    })

            match next.conversations.TryFind read.target, outcome with
            | None, _ -> next, []
            | Some _, Error text -> fail read.target text next
            | Some view, Ok _ when view.session <> read.session -> fail read.target changedReason next
            | Some view, Ok directory ->
                match view.binding with
                | Conversation.Draft draft when draft.workdir <> read.workdir -> fail read.target changedReason next
                | Conversation.Draft draft ->
                    let primary =
                        if draft.setup.worktree = Some true then
                            None
                        else
                            Some draft.workdir

                    match append primary (defaultArg draft.setup.extra_dirs []) directory with
                    | Error text -> fail read.target text next
                    | Ok dirs ->
                        change
                            read.target
                            (ConversationState.setup
                                { draft.setup with
                                    extra_dirs = Some dirs
                                })
                            next
                        |> confirmed read.target directory,
                        []
                | Conversation.Bound _ when not next.connected -> fail read.target reconnectReason next
                | Conversation.Bound session ->
                    match next.sessions.detail session with
                    | Some detail when next.sessions.confirmed session ->
                        if WorkspaceSnapshot.directory detail.workspace = Some read.workdir then
                            bind read.target detail directory next
                        else
                            fail read.target changedReason next
                    | _ -> fail read.target missingDetailReason next
        | _ -> state, []
