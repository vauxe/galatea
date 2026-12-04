namespace Galatea.Tui

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Threading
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
                            while events.Count > 0 && running () do
                                handle (events.Dequeue())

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
            lifetime: CancellationTokenSource,
            createAvatar: AvatarOptions -> (unit -> unit) -> AvatarView,
            ?readPathPicker: PathPickerRead -> CancellationToken -> Result<PathPickerReadResult, string>,
            ?runExternalEditor: (string * string) -> CancellationToken -> Task<Result<string, string>>,
            ?readClipboardImage: CancellationToken -> Task<Result<(string * string) option, string>>,
            ?setupServices: SetupWizard.Services,
            ?autoSetup: bool,
            ?companionGlyphAtlas: Lazy<GlyphFitter.Template array>
        ) =
        // Workers may finish after the caller disposes the cancellation source.
        let cancellation = lifetime.Token

        let mutable exitRejected = false
        let mutable shutdownTask: Task option = None

        let mutable shutdownReply: (string * TaskCompletionSource<Result<unit, string>>) option =
            None

        let mutable submit: ClientEvent -> unit =
            fun _ -> invalidOp "Client has not started."

        let mutable stopped = false
        let pendingChanged = new SemaphoreSlim(0, 1)

        let ready =
            TaskCompletionSource<UiApp>(TaskCreationOptions.RunContinuationsAsynchronously)

        let runExternalEditor = defaultArg runExternalEditor ClientExternalEditor.run

        let enqueue (token: CancellationToken) action =
            task {
                try
                    let! ui = ready.Task.WaitAsync token

                    let! _ =
                        ui.PostAsync(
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

        let post event = submit event
        let act action = post (ClientEvent.Act action)

        let postAsync event =
            enqueue cancellation (fun () -> post event)

        let mutable state =
            { ClientState.create workdir selector with
                setupAutoOpen = defaultArg autoSetup false
            }

        let shells = Dictionary<string, UserShell>()
        let shellTasks = ResizeArray<Task>()
        let backgroundTasks = ResizeArray<Task>()
        let ownedAttachments = ConcurrentDictionary<string, unit>()
        let readClipboardImage = defaultArg readClipboardImage ClientClipboard.readImage

        let trackBackground (work: Task) =
            lock backgroundTasks (fun () ->
                backgroundTasks.RemoveAll(fun task -> task.IsCompletedSuccessfully || task.IsCanceled)
                |> ignore

                backgroundTasks.Add work)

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

        let mutable app: UiApp option = None

        let invalidate () = app |> Option.iter _.Invalidate()

        let preferenceWriter = ClientPreferences.Writer()

        let enqueueCopy =
            ClientClipboard.orderedWrites (fun text token -> copyText app.Value text token)

        let setupWorker =
            setupServices
            |> Option.map (fun services ->
                SetupWizardRunner.Worker(
                    services,
                    (fun action token -> enqueue token action),
                    (fun action -> app |> Option.exists (fun ui -> ui.TryPost action)),
                    enqueueCopy,
                    (ClientEvent.Setup >> post),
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
                companionGlyphAtlas,
                cancellation
            )

        let transport =
            TransportClient(initialConnection, enqueue cancellation, onLoop cancellation, post, cancellation)

        let paths =
            PathPickerWorker(defaultArg readPathPicker PathPickerIO.read, postAsync, cancellation)

        let pulseWake = new SemaphoreSlim(0, 1)
        let mutable pulseTick = 0
        let mutable pulsePending = 0
        let mutable pulseActive = 0
        let mutable reconciledSize = device.Size

        let reconcile () =
            reconciledSize <- device.Size
            invalidate ()

        let reconcileSize () =
            if reconciledSize <> device.Size then
                reconcile ()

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

        let apply event =
            let next, effects = ClientTransition.update Environment.TickCount64 event state
            state <- next
            paths.Reconcile(pathReadId next, next.interaction.reference |> Option.map _.queryId)
            syncConfirmationTimer ()
            effects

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

        let mutable preparedReaders: Map<ReaderKey, TranscriptState> = Map.empty

        let copyWithConfirmation target selection text settle =
            // The committed snapshot owns single-flight clipboard admission.
            if state.interaction.clipboardPending.IsSome || stopped then
                post (ClientEvent.ClipboardBusy target)

                settle false
            else
                let id = Guid.NewGuid().ToString("N")
                post (ClientEvent.ClipboardStarted(id, target, selection))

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

                    do!
                        enqueue cancellation (fun () ->
                            post (ClientEvent.ClipboardFinished(id, target, result))
                            settle (Result.isOk result))
                }
                |> trackBackground

        let mutable frameCopyAttempt = 0L

        let copyClientFrameText text =
            frameCopyAttempt <- frameCopyAttempt + 1L
            let attempt = frameCopyAttempt
            let target = state.active.target

            copyWithConfirmation target None text (fun copied ->
                if attempt = frameCopyAttempt then
                    let retry = if copied then None else Some(target, text)
                    post (ClientEvent.FrameCopyRetryChanged retry))

        let exiting () = state.interaction.exiting

        let requestQuitAgent closeWindow =
            if not (exiting ()) then
                let id = Guid.NewGuid().ToString("N")

                let reply =
                    TaskCompletionSource<Result<unit, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

                shutdownReply <- Some(id, reply)
                act (ClientAction.SetExiting true)
                let send = transport.ShutdownSender(Request.QuitAgent id)
                act (ClientAction.Progress "Stopping the background host…")

                let finish () =
                    task {
                        use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                        deadline.CancelAfter(TimeSpan.FromSeconds 10.)

                        let! result =
                            task {
                                try
                                    match! send deadline.Token with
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
                                    app |> Option.iter _.Stop()
                                | Ok() -> act (ClientAction.SetExiting false)
                                | Error reason ->
                                    act (ClientAction.SetExiting false)
                                    act (ClientAction.Notice reason))
                    }

                shutdownTask <- Some(Task.Run(Func<Task>(fun () -> finish () :> Task)))

        let requestExit () =
            if not (exiting ()) then
                let stopHost = (state.host |> Option.map _.mode) = Some HostMode.Standalone

                let pendingGroupPost =
                    state.pending
                    |> Map.exists (fun _ pending ->
                        match pending.request with
                        | Request.Group(_, GroupRequest.Post _) -> true
                        | _ -> false)

                if stopHost && not pendingGroupPost then
                    requestQuitAgent true
                elif not state.connected then
                    stopped <- true
                    app |> Option.iter _.Stop()
                else
                    act (ClientAction.SetExiting true)
                    exitRejected <- false
                    let generation = transport.Generation
                    act (ClientAction.Progress "Waiting for message confirmation before closing.")

                    let finish () =
                        task {
                            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                            deadline.CancelAfter(TimeSpan.FromSeconds 10.)

                            let mutable shutdownAfterDrain = false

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
                                        do! pendingChanged.WaitAsync deadline.Token

                                let! rejected = onLoop deadline.Token (fun () -> exitRejected)

                                if rejected then
                                    do!
                                        postAsync (
                                            ClientEvent.Act(
                                                ClientAction.Notice
                                                    "Still open because a message was rejected. Check your recovered draft before leaving."
                                            )
                                        )
                                elif stopHost then
                                    shutdownAfterDrain <- true
                                else
                                    let! drain = onLoop deadline.Token (fun () -> transport.Finish generation)
                                    do! drain.WaitAsync deadline.Token

                                    do!
                                        onLoop deadline.Token (fun () ->
                                            if not stopped && state.connected && transport.IsCurrent generation then
                                                stopped <- true
                                                app |> Option.iter _.Stop())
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

                            do!
                                enqueue cancellation (fun () ->
                                    act (ClientAction.SetExiting false)

                                    if shutdownAfterDrain && state.connected && transport.IsCurrent generation then
                                        requestQuitAgent true)
                        }

                    shutdownTask <- Some(Task.Run(Func<Task>(fun () -> finish () :> Task)))

        let execute effect =
            match effect with
            | ClientEffect.Setup work ->
                match setupWorker with
                | Some worker -> worker.Run work
                | None ->
                    post (
                        ClientEvent.Setup(
                            SetupWizardRunner.failure work "Setup services are unavailable in this client."
                        )
                    )
            | ClientEffect.ReadPathPicker(id, request) -> paths.Read(id, request)
            | ClientEffect.SearchPaths(id, directory, query, delayMs) -> paths.Search(id, directory, query, delayMs)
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
            | ClientEffect.Copy(target, text) -> copyWithConfirmation target None text ignore
            | ClientEffect.CopyFrameText text -> copyClientFrameText text
            | ClientEffect.CopySelection(key, snapshot) ->
                let target =
                    match key with
                    | ReaderKey.Group cid -> cid
                    | ReaderKey.Conversation target
                    | ReaderKey.Panel(_, target, _, _) -> target

                copyWithConfirmation target (Some(key, snapshot)) snapshot.SelectedText ignore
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
                                            shells.Remove id |> ignore
                                            post (ClientEvent.ShellFinished(target, id, share, result)))
                                finally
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
                app
                |> Option.iter (fun ui ->
                    ui.Suspend(fun token ->
                        task {
                            let! result = runExternalEditor (text, extension) token
                            return fun () -> post (ClientEvent.ExternalEditFinished(target, version, result))
                        })
                    |> ignore)
            | ClientEffect.Reconnect -> transport.Reconnect()
            | ClientEffect.FocusNext -> app |> Option.iter _.FocusNext()
            | ClientEffect.NotifyAttention message ->
                app
                |> Option.iter (fun ui ->
                    ui.NotifyAttention(
                        "galatea",
                        message,
                        forceBell = (state.preferences.notifications = NotificationMode.Bell)
                    ))
            | ClientEffect.PanAvatar(width, height, dx, dy) -> stage.Pan(state, width, height, dx, dy)
            | ClientEffect.SavePreferences(id, updated) ->
                let baseline = state.preferences

                let write () =
                    match preferencesPath with
                    | Some path -> ClientPreferences.update path (ClientPreferences.mergeEdit baseline updated)
                    | None -> Error "Preferences file path is unavailable."

                preferenceWriter.Enqueue(write, fun result -> postAsync (ClientEvent.PreferencesSaved(id, result)))
                |> trackBackground
            | ClientEffect.ApplyAvatar target -> stage.ApplyAvatar target
            | ClientEffect.RefreshAvatarOptions options -> stage.RefreshAvatarOptions options
            | ClientEffect.ReloadThemes -> stage.ReloadThemes()
            | ClientEffect.ReloadCompanionPacks -> stage.Reload()
            | ClientEffect.QuitAgent closeWindow -> requestQuitAgent closeWindow
            | ClientEffect.Quit -> requestExit ()

        let mutable lastSubscribedSession = None
        let mutable lastSubscribedGroup = None

        let syncSubscription reconnected reopenedGroup =
            let sync desired previous retry makeRequest =
                if desired <> previous || (retry && Option.isSome desired) then
                    let id = Guid.NewGuid().ToString("N")
                    let request = makeRequest id desired

                    if transport.TrySend request then
                        state <- ClientRequests.registerSubscription request state
                        desired
                    else
                        transport.Disconnect(transport.Generation, "Could not synchronize live subscriptions.")
                        previous
                else
                    previous

            if not state.connected then
                lastSubscribedSession <- None
                lastSubscribedGroup <- None
            else
                let desired =
                    ClientState.desiredSubscription state
                    |> Option.map (fun session ->
                        if (ClientState.conversation state).session = Some session then
                            Choice1Of2 session
                        else
                            Choice2Of2 session)

                lastSubscribedSession <-
                    sync desired lastSubscribedSession reconnected (fun id target ->
                        match target with
                        | Some(Choice1Of2 session) -> Request.SubscribeSession(id, session)
                        | Some(Choice2Of2 name) -> Request.Subscribe(id, Some name)
                        | None -> Request.Subscribe(id, None))

                let retry =
                    reopenedGroup
                    && state.subscribedGroup.IsNone
                    && not (
                        state.pending
                        |> Map.exists (fun _ owner ->
                            match owner.request with
                            | Request.Group(_, GroupRequest.Subscribe _) -> true
                            | _ -> false)
                    )

                lastSubscribedGroup <-
                    sync
                        (ClientState.desiredGroupSubscription state)
                        lastSubscribedGroup
                        (reconnected || retry)
                        (fun id target -> Request.Group(id, GroupRequest.Subscribe target))

        let handle event =
            for id, reply in Option.toList shutdownReply do
                match event with
                | ClientEvent.Received(ServerFrame.Reply(HostReply.Quitting confirmed)) when confirmed = id ->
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

            let connected = state.connected
            let groupOpenVersion = state.groupOpenVersion
            let effects = apply event

            match event with
            | ClientEvent.Act ClientAction.ReloadSettings -> stage.Reload()
            | _ -> ()

            syncSubscription (not connected && state.connected) (groupOpenVersion <> state.groupOpenVersion)
            List.iter execute effects

        let loadConfiguration () = post ClientEvent.LoadConfiguration

        let syncPulseActivity () =
            let active = (ClientChrome.activity state).IsSome
            Volatile.Write(&pulseActive, if active then 1 else 0)

            if active && pulseWake.CurrentCount = 0 then
                pulseWake.Release() |> ignore


        member _.Start() =
            submit <-
                eventHandler (fun () -> not stopped && not lifetime.IsCancellationRequested) handle (fun () ->
                    if pendingChanged.CurrentCount = 0 then
                        pendingChanged.Release() |> ignore

                    syncPulseActivity ()
                    invalidate ())

            transport.Start()
            syncSubscription true false
            stage.Reload()

        member _.LoadPreferences() =
            preferencesPath
            |> Option.iter (fun path ->
                let loaded =
                    try
                        ClientPreferences.load path
                    // boundary: Optional preference loading can fail while the client continues with defaults.
                    with error ->
                        Error error.Message

                post (ClientEvent.PreferencesLoaded loaded))

        member _.LoadStartup packet = post (ClientEvent.Received packet)

        member _.LoadInitialSession() = post ClientEvent.LoadInitialSession

        member _.LoadConfiguration() = loadConfiguration ()


        member _.Receive() = transport.Receive()

        member private _.PrepareView(render, drawing) =
            preparedReaders <- Map.empty
            let struct (columns, lines) = device.Size

            let applyTheme framePalette =
                app
                |> Option.iter (fun ui ->
                    ui.Theme <- TerminalTheme.theme framePalette
                    ui.SelectionStyle <- TerminalTheme.selectionStyle framePalette)

            match state.setup with
            | Some wizard ->
                let current, screen =
                    stage.PrepareSetup(drawing, ClientEvent.Setup >> post, state, wizard)

                applyTheme current
                screen
            | None ->
                let framePalette, terminalLink, companionDisplays, nextCompanionCharacter, renderAvatar =
                    stage.PrepareFrame(state, drawing)

                applyTheme framePalette

                let inputs: TerminalClientView.FrameInputs =
                    {
                        columns = columns
                        lines = lines
                        palette = framePalette
                        terminalLink = terminalLink
                        pulse = pulseTick
                        dispatch = act

                        nextCompanionDisplay = fun mode -> companionDisplays[mode]
                        nextCompanionCharacter = nextCompanionCharacter
                        renderAvatar = renderAvatar
                    }

                let prepared = render inputs state
                preparedReaders <- prepared.readers
                prepared.element

        member this.PrepareLayout(render) = this.PrepareView(render, false)
        member this.PrepareFrame(render) = this.PrepareView(render, true)

        member this.CreateUi(render) =
            let mutable firstFrame = true

            let ui =
                UiApp(
                    device,
                    (fun () -> this.PrepareLayout render),
                    frameView = (fun () -> this.PrepareFrame render),
                    themeFor = (fun capabilities -> stage.ConfigureTerminal(state, capabilities)),
                    interaction = (fun () -> state.interaction.terminal),
                    // Frame preparation and input resolve focus and scroll positions.
                    // These owner-loop messages use the same pure transition without
                    // requesting another frame during preparation.
                    onInteractionChange = (fun value -> state <- ClientTransition.commitTerminal value state),
                    onCopyFrameText =
                        (fun text ->
                            if state.setup.IsSome then
                                post (ClientEvent.Setup(SetupWizard.Msg.CopyFrameText text))
                            else
                                copyClientFrameText text),
                    pointerScope =
                        (fun () ->
                            struct (state.active,
                                    state.setup |> Option.map SetupWizard.pointerScope,
                                    state.panel |> Option.map _.scope,
                                    state.interaction.omniPalette.IsSome,
                                    state.interaction.avatar
                                    |> Option.map (fun avatar -> struct (avatar.uiHidden, avatar.display)))
                            :> obj)
                )

            ui.AfterUpdate <-
                fun () ->
                    reconcileSize ()
                    stage.Publish state


            ui.FocusChanged <- ClientEvent.TerminalFocusChanged >> post

            ui.UserActivity <- stage.NotifyUserActivity
            ui.FrameDrawn <- stage.FrameDrawn
            ui.FrameCompleted <- stage.FrameCompleted

            ui.BeforeFrame <-
                fun () ->
                    if firstFrame then
                        firstFrame <- false
                        state.preferences.avatar |> Option.iter (Some >> stage.ApplyAvatar)

                    if Interlocked.Exchange(&pulsePending, 0) = 1 then
                        pulseTick <- pulseTick + 1
                        apply ClientEvent.Tick |> List.iter execute

                    stage.BeforeFrame state

                    let feedback = stage.UpdateFeedback state.feedback

                    if not (obj.ReferenceEquals(feedback, state.feedback)) then
                        state <- { state with feedback = feedback }
                        syncConfirmationTimer ()

            // A control that disappears hands focus to its region, then to the composer.
            ui.Fallback <- fun region targets -> ClientNavigation.fallback state region targets

            // Reader geometry derives from the arranged canvas bounds of this frame.
            ui.LayoutPrepared <-
                fun bounds ->
                    let targets = Set.add state.readerKey (preparedReaders |> Map.keys |> Set.ofSeq)

                    let layoutConversation (viewport: Rect) reader =
                        (TranscriptPane.conversationLayout state viewport.Width viewport.Height reader).reader

                    let prepared =
                        state
                        |> ClientTransition.commitPreparedReaders preparedReaders
                        |> ClientPresentation.prepareReaderLayouts layoutConversation targets bounds

                    preparedReaders <- Map.empty

                    if not (obj.ReferenceEquals(state.interaction.readers, prepared.interaction.readers)) then
                        state <- ClientTransition.commitReaders prepared.interaction.readers state

            ui

        member _.Attach(ui, attach) =
            reconcile ()
            app <- Some ui
            attach ui
            syncPulseActivity ()
            act ClientAction.RefreshGitBranch


        member _.CreateGitClock() =
            let timer = new PeriodicTimer(TimeSpan.FromSeconds 10.)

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
            timer

        member _.CreatePulseClock() =
            let clock =
                task {
                    try
                        while not lifetime.IsCancellationRequested do
                            if Volatile.Read(&pulseActive) = 1 then
                                do! Task.Delay(100, cancellation)
                                Interlocked.Exchange(&pulsePending, 1) |> ignore
                                invalidate ()
                            else
                                do! pulseWake.WaitAsync cancellation
                    with :? OperationCanceledException when lifetime.IsCancellationRequested ->
                        ()
                }

            trackBackground clock


        member private _.RunUi(ui: UiApp) =
            ui.FocusBy(ClientNavigation.resolveFocus state { state.focusOrigin with key = None })
            let running = ui.RunAsync cancellation
            ready.TrySetResult ui |> ignore
            running

        member private _.RunWithCleanup(start: (Task<unit> -> unit) -> Task) =
            task {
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
                    do! start (fun reader -> receive <- reader)
                with
                | :? OperationCanceledException when cancellation.IsCancellationRequested -> ()
                // boundary: Preserve the UI failure while cancelling and joining owned effects.
                | error -> remember error

                stopped <- true
                release cancelConfirmationTimer
                do! join stage.StopCompanion
                release transport.StopSending
                release lifetime.Cancel
                release stage.StopAvatar

                for shell in shells.Values do
                    release shell.Stop

                for running in
                    [
                        yield receive
                        yield! Option.toList shutdownTask
                        yield! shellTasks
                        yield! lock backgroundTasks backgroundTasks.ToArray
                    ] do
                    do! join (fun () -> running)

                do! join (fun () -> paths.Completion)
                do! join (fun () -> stage.Completion)
                do! join transport.Close
                release pulseWake.Dispose
                release pendingChanged.Dispose

                for path in ownedAttachments.Keys do
                    match deleteAttachment path with
                    | Error error -> remember error
                    | Ok() -> ()

                for error in Option.toList failure do
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
            }

        member this.Run(ui, receive) =
            this.RunWithCleanup(fun trackReceive ->
                trackReceive receive
                this.RunUi ui)

        member this.RunClient(attach, startup, loadInitialSession) =
            if loadInitialSession then
                state <- ClientConversations.change selector (ConversationState.bind selector) state

            this.RunWithCleanup(fun trackReceive ->
                task {
                    this.Start()

                    for packet in startup do
                        this.LoadStartup packet

                    this.LoadPreferences()

                    if loadInitialSession then
                        this.LoadInitialSession()

                    this.LoadConfiguration()
                    trackReceive (this.Receive())

                    let ui = this.CreateUi TerminalClientView.prepare
                    this.Attach(ui, attach)
                    use _gitClock = this.CreateGitClock()
                    this.CreatePulseClock()
                    do! this.RunUi ui
                })

        member _.State = state
        member _.Act action = act action
