namespace Galatea.Tui

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Avatar
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Terminal

module internal ClientRuntime =

    /// Serialize input and replies; synchronous effect results run after their triggering event.
    let internal eventHandler running handle changed =
        let events = Queue<ClientEvent>()
        let mutable processing = false

        fun event ->
            if running () then
                events.Enqueue event

                if not processing then
                    processing <- true

                    try
                        while events.Count > 0 do
                            let mutable publish = false

                            while events.Count > 0 && running () do
                                publish <- handle (events.Dequeue()) || publish

                            if publish then
                                changed ()

                            if not (running ()) then
                                events.Clear()
                    finally
                        events.Clear()
                        processing <- false

    /// Owns one terminal client's mutable state and running effects.
    type ClientRun
        (
            device: ITerminalDevice,
            copyText: UiApp -> string -> CancellationToken -> Task<Result<ClipboardDelivery, string>>,
            preferencesPath: string option,
            workdir: string,
            selector: string,
            initialConnection: IClientConnection,
            cancellation: CancellationToken,
            createAvatar: AvatarOptions -> (unit -> unit) -> AvatarView,
            ?readPathPicker: PathPickerRead -> CancellationToken -> Result<PathPickerReadResult, string>,
            ?runExternalEditor: (string * string) -> CancellationToken -> Task<Result<string, string>>,
            ?readClipboardImage: CancellationToken -> Task<Result<(string * string) option, string>>,
            ?setupServices: SetupWizard.Services,
            ?setupLaunch: SetupLaunch,
            ?renderCompanion: CompanionRenderRequest -> TerminalFrame.Image,
            ?loadInitialSession: bool,
            ?initialSetup: SessionSetup,
            ?render: TerminalClientView.FrameInputs -> ClientSnapshot -> PreparedClientView,
            ?frameCommitted: UiFrameTiming * PresentedLayout -> unit
        ) as this =
        let lifetime = CancellationTokenSource.CreateLinkedTokenSource cancellation
        let cancellation = lifetime.Token

        let mutable exitRejected = false

        let mutable shutdownReply: (string * TaskCompletionSource<Result<unit, string>>) option =
            None

        let mutable stopped = false

        let pendingChanged =
            Channel.CreateBounded<unit>(
                BoundedChannelOptions(1, SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite)
            )

        let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable started = 0

        let editDraft = defaultArg runExternalEditor ClientExternalEditor.run
        let dataDirectory = lazy (AgentDirectory.defaultPath ())

        let enqueue (token: CancellationToken) action =
            task {
                try
                    do! ready.Task.WaitAsync token

                    let! _ =
                        this.Ui.PostAsync(
                            (fun () ->
                                if not stopped then
                                    action ()),
                            token
                        )

                    ()
                with :? OperationCanceledException when lifetime.IsCancellationRequested ->
                    ()
            }

        let onLoop (cancellation: CancellationToken) action =
            task {
                let reply =
                    TaskCompletionSource<_>(TaskCreationOptions.RunContinuationsAsynchronously)

                do!
                    enqueue cancellation (fun () ->
                        try
                            reply.TrySetResult(action ()) |> ignore
                        // boundary: UI-loop callback forwards thrown exceptions to the awaiting TaskCompletionSource.
                        with failure ->
                            reply.TrySetException failure |> ignore)

                return! reply.Task.WaitAsync cancellation
            }

        let post event = this.Dispatch event
        let act action = post (ClientEvent.Act action)

        let postAsync event =
            enqueue cancellation (fun () -> post event)

        let loadInitialSession = defaultArg loadInitialSession false
        let render = defaultArg render TerminalClientView.prepare

        let mutable state =
            let initial =
                { ClientState.create workdir selector with
                    setupLaunch = defaultArg setupLaunch SetupLaunch.Manual
                    externalEditorAvailable = runExternalEditor.IsSome || ClientExternalEditor.available ()
                    defaultChatGptAuthPath = AgentDirectory.chatGptAuthPath dataDirectory.Value
                }

            match loadInitialSession, initialSetup with
            | true, _ -> ClientConversations.change selector (ConversationState.bind selector) initial
            | false, Some setup -> ClientConversations.change selector (ConversationState.setup setup) initial
            | false, None -> initial

        let mutable directorInput =
            let initial = state
            lazy (DirectorInput.project initial)

        let shells = ConcurrentDictionary<string, UserShell>(StringComparer.Ordinal)
        let shellTasks = ResizeArray<Task>()
        let backgroundTasks = ConcurrentDictionary<Task, byte>()
        let ownedAttachments = ConcurrentDictionary<string, unit>(StringComparer.Ordinal)
        let readClipboardImage = defaultArg readClipboardImage ClientClipboard.readImage

        let trackBackground (work: Task) =
            if backgroundTasks.TryAdd(work, 0uy) then
                work.ContinueWith(
                    Action<Task>(fun finished -> backgroundTasks.TryRemove finished |> ignore),
                    CancellationToken.None,
                    (TaskContinuationOptions.ExecuteSynchronously
                     ||| TaskContinuationOptions.NotOnFaulted),
                    TaskScheduler.Default
                )
                |> ignore

        let deleteAttachment path =
            try
                ClientClipboard.deleteStaged path
                ownedAttachments.TryRemove path |> ignore
                Ok()
            with
            | :? IOException
            | :? UnauthorizedAccessException as error -> Error error

        let readAttachment id =
            Task.Run(
                Func<Task>(fun () ->
                    task {
                        let! selected = readClipboardImage cancellation

                        let result =
                            selected
                            |> Result.map (
                                Option.map (fun (path, label) ->
                                    ownedAttachments.TryAdd(path, ()) |> ignore

                                    { id = id; path = path; label = label })
                            )

                        do! postAsync (ClientEvent.AttachmentRead(id, result))
                    })
            )
            |> trackBackground

        let invalidate () =
            if ready.Task.IsCompletedSuccessfully then
                this.Ui.Invalidate()

        let preferenceWriter = new ClientPreferences.Writer()

        let clipboardWriter =
            new ClientClipboard.ClipboardWriter((fun text token -> copyText this.Ui text token), cancellation)

        let enqueueCopy text token = clipboardWriter.Write(text, token)

        let setupWorker =
            setupServices
            |> Option.map (fun services ->
                SetupWizardRunner.Worker(
                    services,
                    (fun action token -> enqueue token action),
                    (fun action -> ready.Task.IsCompletedSuccessfully && this.Ui.TryPost action),
                    enqueueCopy,
                    trackBackground,
                    cancellation,
                    preferenceWriter
                ))

        let stage =
            StageController.Stage(
                device,
                preferencesPath,
                invalidate,
                enqueue cancellation,
                post,
                createAvatar,
                renderCompanion,
                cancellation
            )

        let transport =
            TransportClient(initialConnection, enqueue cancellation, onLoop cancellation, post, cancellation)

        let paths =
            PathPickerWorker(defaultArg readPathPicker PathPickerIO.read, postAsync, cancellation)

        let pulseClock = new PeriodicTimer(Timeout.InfiniteTimeSpan)
        let mutable pulseTick = 0
        let mutable pulsePending = 0
        let mutable pulseInterval = 0

        let setPulseInterval interval =
            if interval <> pulseInterval then
                Volatile.Write(&pulseInterval, interval)

                pulseClock.Period <-
                    if interval > 0 then
                        TimeSpan.FromMilliseconds(float interval)
                    else
                        Timeout.InfiniteTimeSpan

        let pathReadId (snapshot: ClientSnapshot) =
            snapshot.panel
            |> Option.bind (fun panel ->
                match panel.state with
                | PanelPage.PathPicker picker -> picker.reading |> Option.map (fun (id, _, _) -> id)
                | _ -> None)

        let mutable confirmationTimer: (int64 * CancellationTokenSource) option = None

        let cancelConfirmationTimer () =
            for _, timer in Option.toList confirmationTimer do
                timer.Cancel()
                timer.Dispose()

            confirmationTimer <- None

        let syncConfirmationTimer () =
            let next = ClientFeedback.confirmationId state.feedback

            if next <> (confirmationTimer |> Option.map fst) then
                cancelConfirmationTimer ()

                for id in Option.toList next do
                    let timer = new CancellationTokenSource()
                    let token = timer.Token
                    confirmationTimer <- Some(id, timer)

                    task {
                        try
                            do! Task.Delay(2500, token)
                            do! enqueue token (fun () -> post (ClientEvent.ConfirmationExpired id))
                        with :? OperationCanceledException when token.IsCancellationRequested ->
                            ()
                    }
                    |> trackBackground

        let openLink target =
            match ConversationLinks.parse target with
            | Some(ConversationLink.Web uri) ->
                try
                    Process.Start(ProcessStartInfo(uri.AbsoluteUri, UseShellExecute = true))
                    |> Option.ofObj
                    |> Option.iter _.Dispose()
                // boundary: External browser launch failure reports a client notice instead of crashing the UI.
                with error ->
                    act (ClientAction.Notice("Cannot open link: " + error.Message))
            | Some(ConversationLink.File(path, line)) ->
                act (ClientAction.Notice($"{path}:{line} · open it in your editor, or reference it with @{path}."))
            | None -> act (ClientAction.Notice "This link is not a web address or a file location.")

        let copyWithConfirmation (pending: ClipboardPending) text =
            let copy = enqueueCopy text cancellation

            task {
                let! result =
                    task {
                        try
                            return! copy
                        // boundary: Report clipboard worker failures to the originating client action.
                        with failure ->
                            return Error failure.Message
                    }

                do! postAsync (ClientEvent.ClipboardFinished(pending.operation, pending.target, result))
            }
            |> trackBackground

        let exiting () = state.interaction.exiting

        let requestQuitAgent closeWindow =
            if not (exiting ()) then
                let id = Guid.NewGuid().ToString("N")

                let reply =
                    TaskCompletionSource<Result<unit, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

                shutdownReply <- Some(id, reply)
                act (ClientAction.SetExiting true)
                act (ClientAction.Progress "Stopping the background host…")

                let finish () =
                    task {
                        use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                        deadline.CancelAfter(TimeSpan.FromSeconds 10.)

                        let! result =
                            task {
                                try
                                    match! transport.SendQuitAgent(id, deadline.Token) with
                                    | Ok() -> return! reply.Task.WaitAsync deadline.Token
                                    | Error problem -> return Error problem.text
                                with
                                | :? OperationCanceledException when lifetime.IsCancellationRequested -> return Ok()
                                | :? OperationCanceledException when deadline.IsCancellationRequested ->
                                    return Error "Shutdown confirmation timed out."
                                // boundary: The shutdown owner reports transport or timeout failure as a UI notice.
                                | error -> return Error("Could not confirm shutdown. " + error.Message)
                            }

                        do!
                            enqueue cancellation (fun () ->
                                shutdownReply <- None

                                match result with
                                | Ok() when closeWindow ->
                                    stopped <- true
                                    this.Ui.Stop()
                                | Ok() -> act (ClientAction.SetExiting false)
                                | Error reason ->
                                    act (ClientAction.SetExiting false)
                                    act (ClientAction.Notice reason))
                    }

                finish () |> trackBackground

        let requestExit () =
            if not (exiting ()) then
                if not state.connected then
                    stopped <- true
                    this.Ui.Stop()
                else
                    act (ClientAction.SetExiting true)
                    exitRejected <- false
                    let generation = transport.Generation
                    act (ClientAction.Progress "Waiting for message confirmation before closing.")

                    let finish () =
                        task {
                            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                            deadline.CancelAfter(TimeSpan.FromSeconds 10.)

                            try
                                let awaitingAdmission () =
                                    if
                                        not exitRejected
                                        && (not state.connected || not (transport.IsCurrent generation))
                                    then
                                        raise (IOException "Connection changed before the message was confirmed.")

                                    not exitRejected
                                    && ((state.conversations |> Map.exists (fun _ view -> not view.queued.IsEmpty))
                                        || (state.pending
                                            |> Map.exists (fun id pending ->
                                                match pending.request with
                                                | Request.Message _
                                                | Request.Group(_, GroupRequest.Post _) ->
                                                    not (ClientState.admissionUnknown id state)
                                                | _ -> false)))

                                let mutable pending = true

                                while pending do
                                    let! remaining = onLoop deadline.Token awaitingAdmission
                                    pending <- remaining

                                    if pending then
                                        do! pendingChanged.Reader.ReadAsync deadline.Token

                                let! rejected = onLoop deadline.Token (fun () -> exitRejected)

                                if rejected then
                                    do!
                                        postAsync (
                                            ClientEvent.Act(
                                                ClientAction.Notice
                                                    "Still open because a message was rejected. Check your recovered draft before leaving."
                                            )
                                        )
                                else
                                    let! drain = onLoop deadline.Token (fun () -> transport.Finish generation)
                                    do! drain.WaitAsync deadline.Token

                                    do!
                                        onLoop deadline.Token (fun () ->
                                            if not stopped && state.connected && transport.IsCurrent generation then
                                                stopped <- true
                                                this.Ui.Stop())
                            with
                            | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                            // boundary: Exit-drain failure disconnects the transport and preserves drafts with a notice.
                            | error ->
                                do!
                                    enqueue cancellation (fun () ->
                                        transport.Disconnect(generation, error.Message)

                                        act (
                                            ClientAction.Notice
                                                "Still open because some messages are unconfirmed. Check or retry your messages before leaving."
                                        ))

                            do! enqueue cancellation (fun () -> act (ClientAction.SetExiting false))
                        }

                    Task.Run(Func<Task>(fun () -> finish () :> Task)) |> trackBackground

        let suspendEditor edit finished =
            if
                this.Ui.Suspend(fun token ->
                    task {
                        let! result = edit token
                        return fun () -> post (finished result)
                    })
            then
                post ClientEvent.ExternalEditorStarted

        let execute effect =
            match effect with
            | ClientEffect.Setup work ->
                match setupWorker with
                | Some worker -> worker.Run(work, ClientEvent.Setup >> post)
                | None ->
                    post (
                        ClientEvent.Setup(
                            SetupWizardRunner.failure work "Setup services are unavailable in this client."
                        )
                    )
            | ClientEffect.ReadPathPicker(id, request) -> paths.Read(id, request)
            | ClientEffect.SearchPaths(id, directory, query, delayMs) -> paths.Search(id, directory, query, delayMs)
            | ClientEffect.ResolveExtraDirectory(id, workdir, path, access) ->
                let running =
                    Task.Run<unit>(
                        Func<Task<unit>>(fun () ->
                            postAsync (
                                ClientEvent.ExtraDirectoryResolved(
                                    id,
                                    LocalPaths.resolveExtraDirectory workdir path access
                                )
                            )),
                        cancellation
                    )

                trackBackground running
            | ClientEffect.Send request ->
                if not (transport.TrySend request) then
                    post (
                        ClientEvent.Received(
                            ServerFrame.Problem
                                {
                                    owner = ProblemOwner.Request(Request.id request)
                                    code = ProblemCode.Unavailable
                                    text = "Client send queue is full or closed; request was not sent."
                                }
                        )
                    )
            | ClientEffect.Copy(_, text)
            | ClientEffect.CopyFrameText text -> copyWithConfirmation state.interaction.clipboardPending.Value text
            | ClientEffect.CopySelection(_, snapshot) ->
                copyWithConfirmation state.interaction.clipboardPending.Value snapshot.SelectedText
            | ClientEffect.ReadGitBranch(target, id, directory) ->
                let running =
                    Task.Run<unit>(
                        Func<Task<unit>>(fun () ->
                            task {
                                let! branch = ClientGit.readBranch directory cancellation
                                do! postAsync (ClientEvent.GitBranchRead(target, id, directory, branch))
                            })
                    )

                trackBackground running
            | ClientEffect.RunShell(target, id, directory, command, share) ->
                let shell =
                    new UserShell(command, directory, fun text -> postAsync (ClientEvent.ShellOutput(target, id, text)))

                shells[id] <- shell

                let running =
                    Task.Run<unit>(
                        Func<Task<unit>>(fun () ->
                            task {
                                try
                                    let! result = shell.Run cancellation

                                    do!
                                        enqueue cancellation (fun () ->
                                            post (ClientEvent.ShellFinished(target, id, share, result)))
                                finally
                                    shells.TryRemove id |> ignore
                                    (shell :> IDisposable).Dispose()
                            })
                    )

                shellTasks.RemoveAll(fun work -> work.IsCompletedSuccessfully || work.IsCanceled)
                |> ignore

                shellTasks.Add running
            | ClientEffect.InterruptShell id ->
                match shells.TryGetValue id with
                | true, shell -> shell.Interrupt()
                | _ -> ()
            | ClientEffect.OpenLink target -> openLink target
            | ClientEffect.ReadAttachment id -> readAttachment id
            | ClientEffect.ReleaseAttachments paths ->
                for path in paths do
                    if
                        ownedAttachments.ContainsKey path
                        && not (ClientDrafts.holdsAttachment path state)
                    then
                        match deleteAttachment path with
                        | Ok() -> ()
                        | Error error -> act (ClientAction.Notice("Could not remove staged image. " + error.Message))
            | ClientEffect.OpenExternalEditor(target, version, text, extension) ->
                suspendEditor (editDraft (text, extension)) (fun result ->
                    ClientEvent.ExternalEditFinished(target, version, result))
            | ClientEffect.EditProjectMemory(target, workspace) ->
                let path, memoryFor =
                    match workspace with
                    | ProjectMemoryWorkspace.Draft path -> path, ProjectMemory.forWorkspace
                    | ProjectMemoryWorkspace.Bound path -> path, ProjectMemory.forBoundWorkspace

                let finished result =
                    ClientEvent.ProjectMemoryEditFinished(target, result)

                if Directory.Exists path then
                    suspendEditor
                        (fun token ->
                            let memory = memoryFor dataDirectory.Value path
                            ClientExternalEditor.runProjectMemory runExternalEditor memory token)
                        finished
                else
                    post (finished (Error "Choose an existing working directory first."))
            | ClientEffect.Reconnect -> transport.Reconnect()
            | ClientEffect.FocusNext -> this.Ui.FocusNext()
            | ClientEffect.NotifyAttention message ->
                this.Ui.NotifyAttention(
                    "galatea",
                    message,
                    forceBell = (state.preferences.notifications = NotificationMode.Bell)
                )
            | ClientEffect.PanAvatar(width, height, dx, dy) -> stage.Pan(state, width, height, dx, dy)
            | ClientEffect.SavePreferences(id, updated) ->
                let baseline = state.preferences

                let write () =
                    match preferencesPath with
                    | Some path -> ClientPreferences.updateAsync path (ClientPreferences.mergeEdit baseline updated)
                    | None -> Task.FromResult(Error "Preferences file path is unavailable.")

                preferenceWriter.Enqueue(write, fun result -> postAsync (ClientEvent.PreferencesSaved(id, result)))
                |> trackBackground
            | ClientEffect.ApplyAvatar target -> stage.ApplyAvatar target
            | ClientEffect.ReloadThemes -> stage.ReloadThemes()
            | ClientEffect.ReloadCompanionPacks -> stage.Reload()
            | ClientEffect.QuitAgent closeWindow -> requestQuitAgent closeWindow
            | ClientEffect.Quit -> requestExit ()

        let handle event =
            for id, reply in Option.toList shutdownReply do
                match event with
                | ClientEvent.Received(ServerFrame.Reply(confirmed, HostReply.Quitting)) when confirmed = id ->
                    reply.TrySetResult(Ok()) |> ignore
                | ClientEvent.Received(ServerFrame.Problem problem) when problem.id = Some id ->
                    reply.TrySetResult(Error problem.text) |> ignore
                | ClientEvent.InvalidReply(replyId, reason) when replyId = id ->
                    reply.TrySetResult(Error reason) |> ignore
                | ClientEvent.Received frame when Response.requestId frame = Some id ->
                    reply.TrySetResult(Error Response.mismatch) |> ignore
                | ClientEvent.Disconnected reason ->
                    reply.TrySetResult(Error("Could not confirm shutdown. " + reason)) |> ignore
                | _ -> ()

            match event with
            | ClientEvent.Received(ServerFrame.Problem problem) when exiting () ->
                match problem.id |> Option.bind state.pending.TryFind with
                | Some pending ->
                    match pending.request with
                    | Request.Message _
                    | Request.Group(_, GroupRequest.Post _) -> exitRejected <- true
                    | _ -> ()
                | None -> ()
            | _ -> ()

            let next, effects = ClientTransition.update Environment.TickCount64 event state
            state <- next

            match event with
            | ClientEvent.ReadersPrepared _ -> false
            | ClientEvent.Tick ->
                pulseTick <- pulseTick + 1
                false
            | ClientEvent.StageFeedbackChanged _ ->
                syncConfirmationTimer ()
                false
            | _ ->
                let next, subscriptions = ClientState.prepareSubscriptions next
                state <- next
                directorInput <- lazy (DirectorInput.project next)
                paths.Reconcile(pathReadId next, next.interaction.reference |> Option.map _.queryId)
                syncConfirmationTimer ()

                if subscriptions |> List.exists (transport.TrySend >> not) then
                    transport.Disconnect(transport.Generation, "Could not synchronize live subscriptions.")

                List.iter execute effects

                true

        let dispatch =
            eventHandler (fun () -> not stopped && not cancellation.IsCancellationRequested) handle (fun () ->
                pendingChanged.Writer.TryWrite() |> ignore
                invalidate ())

        let loadPreferences () =
            preferencesPath
            |> Option.iter (fun path ->
                let loaded =
                    try
                        ClientPreferences.load path
                    // boundary: Optional preference loading can fail while the client continues with defaults.
                    with error ->
                        Error error.Message

                post (ClientEvent.PreferencesLoaded loaded))

        let frameView () =
            let frame palette element layoutPrepared =
                {
                    Element = element
                    Theme = TerminalTheme.theme palette
                    SelectionStyle = TerminalTheme.selectionStyle palette
                    LayoutPrepared = layoutPrepared
                }

            match state.panel with
            | Some {
                       state = PanelPage.Setup wizard
                       scope = id
                   } ->
                let scope = { id = id }

                let dispatch message =
                    if state.panel |> Option.exists (fun panel -> panel.scope = scope.id) then
                        post (ClientEvent.Setup message)

                let palette, screen = stage.PrepareSetup(dispatch, scope, state, wizard)
                frame palette screen (fun _ -> setPulseInterval 0)
            | _ ->
                let struct (columns, lines) = device.Size

                let palette, terminalLink, character, renderAvatar = stage.PrepareFrame state

                let prepared =
                    render
                        {
                            columns = columns
                            lines = lines
                            palette = palette
                            terminalLink = terminalLink
                            pulse = pulseTick
                            dispatch = act
                            nextCompanionCharacter = character
                            renderAvatar = renderAvatar
                        }
                        state

                frame palette prepared.element (fun bounds ->
                    post (ClientEvent.ReadersPrepared(prepared.readers, bounds))
                    setPulseInterval (TranscriptPane.pulseInterval state bounds))

        let mutable firstFrame = true

        let ui =
            UiApp(
                device,
                frameView,
                interaction = (fun () -> state.interaction.terminal),
                onInteractionChange = (fun interaction -> state <- ClientTransition.commitTerminal interaction state),
                onCopyFrameText =
                    (fun text ->
                        if state.setup.IsSome then
                            post (ClientEvent.Setup(SetupWizard.Msg.CopyFrameText text))
                        else
                            post (ClientEvent.FrameCopyRequested text)),
                pointerScope =
                    (fun () ->
                        struct (state.active,
                                state.setup |> Option.map SetupWizard.pointerScope,
                                state.panel |> Option.map _.scope,
                                state.interaction.omniPalette.IsSome,
                                state.interaction.avatar
                                |> Option.map (fun avatar -> struct (avatar.uiHidden, state.stageDisplay)))
                        :> obj),
                capabilitiesChanged =
                    (fun capabilities ->
                        stage.ConfigureTerminal capabilities

                        post (
                            ClientEvent.TerminalGraphicsChanged(
                                AvatarInteraction.automaticGraphics (Some capabilities)
                            )
                        )),
                focusChanged = (ClientEvent.TerminalFocusChanged >> post),
                userActivity = stage.NotifyUserActivity,
                frameDrawn = stage.FrameDrawn,
                frameCompleted = stage.FrameCompleted,
                ?frameCommitted = frameCommitted,
                beforeFrame =
                    (fun () ->
                        if firstFrame then
                            firstFrame <- false
                            state.preferences.avatar |> Option.iter (Some >> stage.ApplyAvatar)

                        let pulsed = Interlocked.Exchange(&pulsePending, 0) = 1 && pulseInterval > 0

                        if pulsed then
                            post ClientEvent.Tick

                        let paletteChanged =
                            stage.BeforeFrame(
                                state,
                                { directorInput.Value with
                                    transitionMs = state.nowMs
                                }
                            )

                        let feedback = stage.UpdateFeedback state.feedback

                        let feedbackChanged = not (obj.ReferenceEquals(feedback, state.feedback))

                        if feedbackChanged then
                            post (ClientEvent.StageFeedbackChanged feedback)

                        pulsed
                        || paletteChanged
                        || feedbackChanged
                        || state.setup.IsSome
                        || state.interaction.avatar.IsSome),
                fallback = (fun region targets -> ClientNavigation.fallback state region targets)
            )

        let startGitClock (timer: PeriodicTimer) =

            let clock =
                task {
                    try
                        let mutable active = true

                        while active do
                            let! tick = timer.WaitForNextTickAsync cancellation
                            active <- tick

                            if tick then
                                do! postAsync (ClientEvent.Act ClientAction.RefreshGitBranch)
                    with :? OperationCanceledException when lifetime.IsCancellationRequested ->
                        ()
                }

            trackBackground clock

        let startPulseClock () =
            let clock =
                task {
                    try
                        let mutable active = true

                        while active do
                            let! tick = pulseClock.WaitForNextTickAsync cancellation
                            active <- tick

                            if tick && Volatile.Read(&pulseInterval) > 0 then
                                Interlocked.Exchange(&pulsePending, 1) |> ignore
                                invalidate ()
                    with :? OperationCanceledException when lifetime.IsCancellationRequested ->
                        ()
                }

            trackBackground clock


        member private _.Ui: UiApp = ui
        member private _.Dispatch(event: ClientEvent) = dispatch event

        member _.Run(attach, startup) =
            task {
                if Interlocked.Exchange(&started, 1) <> 0 then
                    invalidOp "A client run can only start once."

                use _lifetime = lifetime
                use _pulseClock = pulseClock
                let mutable receive = Task.CompletedTask
                let mutable failure: exn option = None

                let remember error =
                    if failure.IsNone then
                        failure <- Some error

                let join (work: unit -> Task) =
                    task {
                        try
                            do! work ()
                        with
                        | :? OperationCanceledException -> ()
                        // boundary: Client shutdown joins all owners before rethrowing the first fault.
                        | error -> remember error
                    }

                let release work =
                    try
                        work ()
                    // boundary: Continue client resource cleanup after a synchronous disposal failure.
                    with error ->
                        remember error

                try
                    for packet in startup do
                        post (ClientEvent.Received packet)

                    loadPreferences ()

                    if loadInitialSession then
                        post ClientEvent.LoadInitialSession

                    post ClientEvent.LoadConfiguration
                    stage.Reload()
                    act ClientAction.RefreshGitBranch
                    attach ui
                    ui.FocusBy(ClientNavigation.resolveFocus state { state.focusOrigin with key = None })
                    use timer = new PeriodicTimer(TimeSpan.FromSeconds 10.)
                    startGitClock timer
                    startPulseClock ()
                    receive <- transport.Receive()
                    let running = ui.RunAsync cancellation
                    ready.SetResult()
                    do! running
                with
                | :? OperationCanceledException when cancellation.IsCancellationRequested -> ()
                // boundary: Preserve the UI failure while cancelling and joining owned effects.
                | error -> remember error

                stopped <- true
                release cancelConfirmationTimer
                do! join stage.StopCompanion
                release transport.StopSending
                do! join lifetime.CancelAsync
                release stage.StopAvatar

                for shell in shells.Values do
                    release shell.Stop

                do! join clipboardWriter.Close
                do! join preferenceWriter.Close

                for running in [ yield receive; yield! shellTasks; yield! backgroundTasks.Keys ] do
                    do! join (fun () -> running)

                do! join (fun () -> paths.Completion)
                do! join (fun () -> stage.Completion)
                do! join transport.Close

                for path in ownedAttachments.Keys do
                    match deleteAttachment path with
                    | Error error -> remember error
                    | Ok() -> ()

                for error in Option.toList failure do
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
            }

        member _.State = state
        member _.Act action = act action

module TerminalClient =
    let internal runWithStartup setupServices setupLaunch preferencesPath workdir initialSetup connect cancellation =
        match TerminalDevice.console () with
        | Error problem -> Task.FromResult(Error problem)
        | Ok device ->
            task {
                use _device = device :?> IDisposable

                match! connect () with
                | Error problem -> return Error problem
                | Ok(connection, startup, session: string option) ->
                    let selector =
                        session
                        |> Option.defaultWith (fun () -> "session-" + Guid.NewGuid().ToString("N"))

                    try
                        do!
                            ClientRuntime
                                .ClientRun(
                                    device,
                                    (fun ui ->
                                        ClientClipboard.copyText
                                            (TerminalCapabilities.environment device None)
                                            ui.ClipboardWriter),
                                    Some preferencesPath,
                                    workdir,
                                    selector,
                                    connection,
                                    cancellation,
                                    AvatarView.create,
                                    setupServices = setupServices,
                                    setupLaunch = setupLaunch,
                                    loadInitialSession = session.IsSome,
                                    initialSetup = initialSetup
                                )
                                .Run(ignore, startup)

                        return Ok()
                    // boundary: ClientRun releases the attached transport before reporting a terminal failure.
                    with failure ->
                        return Error failure.Message
            }
