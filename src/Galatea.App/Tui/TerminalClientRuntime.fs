namespace Galatea.Tui

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.Avatar
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Terminal

module internal TerminalClientRuntime =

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
                        while events.Count > 0 && running () do
                            handle (events.Dequeue())

                        changed ()
                    finally
                        events.Clear()
                        processing <- false


    type internal CompanionDiscovery
        (
            discover: unit -> CompanionPack list * string list,
            enqueue: (unit -> unit) -> Task<unit>,
            apply: CompanionPack list * string list -> unit,
            cancellation: CancellationToken
        ) =
        let work =
            Channel.CreateBounded<int64>(BoundedChannelOptions(1, FullMode = BoundedChannelFullMode.DropOldest))

        let mutable version = 0L

        let worker =
            Task.Run(
                Func<Task>(fun () ->
                    task {
                        try
                            while not cancellation.IsCancellationRequested do
                                let! current = work.Reader.ReadAsync cancellation
                                let catalog = discover ()

                                do!
                                    enqueue (fun () ->
                                        if
                                            not cancellation.IsCancellationRequested
                                            && current = Interlocked.Read(&version)
                                        then
                                            apply catalog)
                        with :? OperationCanceledException when cancellation.IsCancellationRequested ->
                            ()
                    })
            )

        member _.Reload() =
            work.Writer.TryWrite(Interlocked.Increment(&version)) |> ignore

        member _.Completion = worker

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
            reconnect: SemaphoreSlim,
            pendingChanged: SemaphoreSlim,
            createAvatar: AvatarOptions -> (unit -> unit) -> AvatarView,
            ?readPathPicker: PathPickerRead -> CancellationToken -> Result<PathPickerReadResult, string>,
            ?runExternalEditor: (string * string) -> CancellationToken -> Task<Result<string, string>>,
            ?readClipboardImage: CancellationToken -> Task<Result<(string * string) option, string>>,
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

        let mutable state = ClientState.create workdir selector
        let mutable connection = initialConnection

        let shells = Dictionary<string, UserShell>()
        let shellTasks = ResizeArray<Task>()
        let backgroundTasks = ResizeArray<Task>()
        let ownedAttachments = ConcurrentDictionary<string, unit>()
        let readClipboardImage = defaultArg readClipboardImage ClientClipboard.readImage

        let trackBackground (work: Task) =
            backgroundTasks.RemoveAll(fun task -> task.IsCompletedSuccessfully || task.IsCanceled)
            |> ignore

            backgroundTasks.Add work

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

        let pathPickerWork =
            Channel.CreateBounded<string * PathPickerRead>(
                BoundedChannelOptions(
                    1,
                    SingleReader = true,
                    SingleWriter = true,
                    FullMode = BoundedChannelFullMode.DropOldest
                )
            )

        let pathPickerGate = obj ()
        let mutable currentPathRead = None
        let mutable activePathCancellation: CancellationTokenSource option = None
        let readPathPicker = defaultArg readPathPicker PathPickerIO.read

        let readPathPickerRequest id request =
            let pending =
                lock pathPickerGate (fun () ->
                    if currentPathRead = Some id then
                        let source = CancellationTokenSource.CreateLinkedTokenSource cancellation
                        activePathCancellation <- Some source
                        Some source
                    else
                        None)

            match pending with
            | Some source ->
                use source = source

                try
                    try
                        let result = readPathPicker request source.Token
                        source.Token.ThrowIfCancellationRequested()
                        Some result
                    with
                    | :? OperationCanceledException when source.IsCancellationRequested -> None
                    // boundary: A failed filesystem request reports a picker error and leaves the worker available.
                    | error -> Some(Error error.Message)
                finally
                    lock pathPickerGate (fun () -> activePathCancellation <- None)
            | None -> None

        let runPathPicker =
            lazy
                (Task.Run(
                    Func<Task>(fun () ->
                        task {
                            while not cancellation.IsCancellationRequested do
                                let! id, request = pathPickerWork.Reader.ReadAsync(cancellation)

                                match readPathPickerRequest id request with
                                | Some result -> do! postAsync (ClientEvent.PathPickerRead(id, result))
                                | None -> ()
                        })
                 )
                 |> trackBackground)

        let referenceSearches = Dictionary<string, CancellationTokenSource * Task>()
        let mutable app: UiApp option = None

        let mutable palette = TerminalTheme.createForBackground None

        let invalidate () = app |> Option.iter _.Invalidate()

        let companionsDirectory =
            preferencesPath
            |> Option.map (fun path -> Path.Combine(Path.GetDirectoryName path |> nonNull, "companions"))

        let companion =
            new CompanionView(
                companionsDirectory,
                invalidate,
                discoverOnCreate = false,
                ?glyphAtlas = companionGlyphAtlas
            )

        let mutable companionDiscoveryProgress: ClientProgress option = None

        let framePalette () =
            let struct (columns, lines) = device.Size

            let backdropActive =
                if state.preferences.avatar.IsSome then
                    state.interaction.avatar.IsSome
                    && TerminalLayout.pmxBackdropActive columns lines
                else
                    state.interaction.avatar
                    |> Option.exists (fun interaction -> companion.CanRenderBackdrop(columns, lines, interaction))

            let current =
                if backdropActive && palette.RecessedWell = Color.Default then
                    TerminalTheme.avatarPalette
                else
                    palette

            if palette.SelectionTint = Color.Default then
                { current with
                    SelectionTint = Color.Default }
            else
                current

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

        let focusOrigin = ClientNavigation.origin

        let restoreFocus origin =
            app
            |> Option.iter (fun value -> value.FocusBy(ClientNavigation.resolveFocus origin))

        let focus name =
            restoreFocus { key = None; region = name }

        let pathReadId (snapshot: ClientSnapshot) =
            snapshot.panel
            |> Option.bind (fun panel ->
                match panel.state with
                | PanelState.PathPicker picker -> picker.reading |> Option.map (fun (id, _, _) -> id)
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
            let nextPathRead = pathReadId next

            if nextPathRead <> pathReadId state then
                lock pathPickerGate (fun () ->
                    currentPathRead <- nextPathRead
                    activePathCancellation |> Option.iter _.Cancel())

            state <- next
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
                act (
                    ClientAction.Notice(
                        sprintf "%s:%d · open it in your editor, or reference it with @%s." path line path
                    )
                )
            | None -> act (ClientAction.Notice "This link is not a web address or a file location.")

        let mutable sender: OrderedConnectionSender<IClientConnection> option = None
        let mutable copySequence = 0L

        let mutable avatar: (AvatarView * AvatarOptions) option = None
        let mutable terminalCapabilities: TerminalCapabilities option = None
        let mutable preparedReaders: Map<ReaderKey, TranscriptState> = Map.empty
        let mutable failure: exn option = None

        let takeAvatar () =
            let current = avatar
            avatar <- None
            current |> Option.map (fun (view, _) -> view :> IDisposable)

        let clearAvatar () =
            let previous = takeAvatar ()

            previous
            |> Option.iter (fun old ->
                let running =
                    Task.Run(
                        Func<Task>(fun () ->
                            task {
                                try
                                    old.Dispose()
                                // boundary: Background avatar disposal reports cleanup failures to the UI loop.
                                with error ->
                                    do!
                                        postAsync (
                                            ClientEvent.Act(
                                                ClientAction.Notice(
                                                    "Avatar renderer cleanup failed: " + error.Message
                                                )
                                            )
                                        )
                            })
                    )

                trackBackground running)

        let publishAvatar () =
            match avatar, state.interaction.avatar with
            | Some(value, _), Some interaction ->
                let struct (columns, lines) = device.Size

                value.Publish(columns, lines, interaction, state, framePalette (), scrimsFollow = true)
            | _ -> ()

            let resolved = companion.Resolve state |> Option.map _.Id

            if state.companionCharacter <> resolved then
                post (ClientEvent.CompanionResolved resolved)

            match state.interaction.avatar with
            | Some stage when not stage.uiHidden ->
                match stage.display with
                | StageDisplay.Pmx _ when avatar.IsNone -> act ClientAction.ClearStage
                | StageDisplay.Companion _ when resolved.IsNone -> act ClientAction.ClearStage
                | _ -> ()
            | _ -> ()

            if state.preferences.avatar.IsSome then
                companion.Suspend()
            else
                if resolved.IsSome && state.interaction.avatar.IsNone then
                    act (ClientAction.EnableCompanion state.preferences.companion)

                match state.interaction.avatar with
                | Some interaction ->
                    let struct (columns, lines) = device.Size
                    companion.Publish(columns, lines, interaction, state)
                | None -> companion.Suspend()

        let companionDiscovery =
            CompanionDiscovery(
                (fun () ->
                    companionsDirectory
                    |> Option.map CompanionCatalog.discover
                    |> Option.defaultValue ([], [])),
                enqueue cancellation,
                (fun catalog ->
                    companion.SetPacks catalog
                    post (ClientEvent.CompanionPacksDiscovered(companion.Packs |> List.map _.Id))),
                cancellation
            )

        do trackBackground companionDiscovery.Completion

        let reloadCompanionPacks () = companionDiscovery.Reload()

        let applyAvatar (nextOptions: AvatarOptions option) =
            match nextOptions with
            | None -> clearAvatar ()
            | Some options ->
                match avatar with
                | Some(view, current) when current.Model = options.Model ->
                    avatar <- Some(view, options)
                    act (ClientAction.Avatar(AvatarAction.ApplyOptions(current, options, terminalCapabilities)))
                | _ ->
                    clearAvatar ()

                    let created =
                        try
                            Some(createAvatar options invalidate)
                        // boundary: Optional avatar initialization failure disables presentation without ending the client.
                        with error ->
                            act (ClientAction.DisableAvatar("Avatar disabled: " + error.Message))
                            None

                    created
                    |> Option.iter (fun view ->
                        let options = view.Options
                        avatar <- Some(view, options)
                        terminalCapabilities |> Option.iter view.ConfigureTerminal
                        act (ClientAction.EnableAvatar options)

                        terminalCapabilities
                        |> Option.iter (fun caps ->
                            act (ClientAction.Avatar(AvatarInteraction.configureGraphics options caps)))

                        view.Start())

        let copyWithConfirmation target selection text settle =
            // The committed snapshot owns single-flight clipboard admission.
            if state.interaction.clipboardPending.IsSome || stopped then
                post (ClientEvent.ClipboardBusy target)
                settle false
            else
                copySequence <- copySequence + 1L
                let id = string<int64> copySequence
                post (ClientEvent.ClipboardStarted(id, target, selection))

                let write = copyText app.Value

                let copy =
                    Task.Run<Result<ClipboardDelivery, string>>(
                        Func<Task<Result<ClipboardDelivery, string>>>(fun () ->
                            task {
                                try
                                    return! write text cancellation
                                // boundary: Background clipboard worker converts unexpected exceptions into ClipboardFinished Error.
                                with failure ->
                                    return Error failure.Message
                            })
                    )

                task {
                    let! result = copy

                    do!
                        enqueue cancellation (fun () ->
                            post (ClientEvent.ClipboardFinished(id, target, result))
                            settle (Result.isOk result))
                }
                |> trackBackground

        let mutable frameCopyAttempt = 0L

        let copyFrameText text =
            frameCopyAttempt <- frameCopyAttempt + 1L
            let attempt = frameCopyAttempt
            let target = state.active.target

            copyWithConfirmation target None text (fun copied ->
                if attempt = frameCopyAttempt then
                    let retry = if copied then None else Some(target, text)
                    post (ClientEvent.FrameCopyRetryChanged retry))

        let disconnected (source: IClientConnection) detail =
            if not stopped && obj.ReferenceEquals(source, connection) && state.connected then
                sender |> Option.iter _.Close()
                post (ClientEvent.Disconnected detail)
                // Wake the reader and retire this transport. Its work is admission-unknown.
                source.Close() |> trackBackground

        let createSender source =
            let writer =
                new OrderedConnectionSender<IClientConnection>(
                    source,
                    (fun source request cancellation -> source.Send(request, cancellation)),
                    (fun source _request result ->
                        enqueue cancellation (fun () ->
                            if obj.ReferenceEquals(source, connection) then
                                match result with
                                | SendOutcome.Sent -> ()
                                | SendOutcome.Problem problem ->
                                    post (ClientEvent.Received(Notification.Problem problem))
                                | SendOutcome.TimedOut -> disconnected source "Sending timed out before confirmation."
                                | SendOutcome.Failed error -> disconnected source error.Message)),
                    128,
                    TimeSpan.FromSeconds 10.,
                    cancellation
                )

            task {
                try
                    do! writer.Completion
                // boundary: Background sender monitor reports unexpected loop termination as client disconnection.
                with error ->
                    do!
                        enqueue cancellation (fun () ->
                            disconnected source ("Couldn't send to Galatea. " + error.GetBaseException().Message))
            }
            |> trackBackground

            writer

        let exiting () = state.interaction.exiting

        let requestQuitAgent closeWindow =
            if not (exiting ()) then
                let id = Guid.NewGuid().ToString("N")

                let reply =
                    TaskCompletionSource<Result<unit, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

                shutdownReply <- Some(id, reply)
                act (ClientAction.SetExiting true)
                let source = connection
                act (ClientAction.Progress "Stopping the background host…")

                let finish () =
                    task {
                        use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                        deadline.CancelAfter(TimeSpan.FromSeconds 10.)

                        let! result =
                            task {
                                try
                                    match! source.Send(Request.QuitAgent id, deadline.Token) with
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

                let pendingChannelPost =
                    state.pending
                    |> Map.exists (fun _ pending ->
                        match pending.request with
                        | Request.Channel(_, ChannelRequest.Post _) -> true
                        | _ -> false)

                if stopHost && not pendingChannelPost then
                    requestQuitAgent true
                elif not state.connected then
                    stopped <- true
                    app |> Option.iter _.Stop()
                else
                    act (ClientAction.SetExiting true)
                    exitRejected <- false
                    let source = connection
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
                                        && (not state.connected || not (obj.ReferenceEquals(source, connection)))
                                    then
                                        raise (IOException "Connection changed before the message was confirmed.")

                                    not exitRejected
                                    && ((state.conversations |> Map.exists (fun _ view -> not view.queued.IsEmpty))
                                        || (state.pending
                                            |> Map.exists (fun id pending ->
                                                match pending.request with
                                                | Request.Message _
                                                | Request.Channel(_, ChannelRequest.Post _) ->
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
                                    let! writer = onLoop deadline.Token (fun () -> sender)

                                    match writer with
                                    | Some value -> do! value.Finish().WaitAsync deadline.Token
                                    | None -> ()

                                    do!
                                        onLoop deadline.Token (fun () ->
                                            if
                                                not stopped
                                                && state.connected
                                                && obj.ReferenceEquals(source, connection)
                                            then
                                                stopped <- true
                                                app |> Option.iter _.Stop())
                            with
                            | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                            // boundary: Exit-drain failure disconnects the transport and preserves drafts with a notice.
                            | error ->
                                do!
                                    enqueue cancellation (fun () ->
                                        disconnected source error.Message

                                        act (
                                            ClientAction.Notice
                                                "Still open because some messages are unconfirmed. Check or retry your messages before leaving."
                                        ))

                            do!
                                enqueue cancellation (fun () ->
                                    act (ClientAction.SetExiting false)

                                    if
                                        shutdownAfterDrain
                                        && state.connected
                                        && obj.ReferenceEquals(source, connection)
                                    then
                                        requestQuitAgent true)
                        }

                    shutdownTask <- Some(Task.Run(Func<Task>(fun () -> finish () :> Task)))

        let execute effect =
            match effect with
            | ClientEffect.ReadPathPicker(id, request) ->
                runPathPicker.Force()
                pathPickerWork.Writer.TryWrite(id, request) |> ignore
            | ClientEffect.SearchPaths(id, target, directory, query, delayMs) ->
                match referenceSearches.TryGetValue target with
                | true, (previousCancel, previousTask) ->
                    referenceSearches.Remove target |> ignore
                    previousCancel.Cancel()

                    let cleanup =
                        task {
                            try
                                try
                                    do! previousTask
                                with :? OperationCanceledException ->
                                    ()
                            finally
                                previousCancel.Dispose()
                        }

                    trackBackground cleanup
                | _ -> ()

                let pending = CancellationTokenSource.CreateLinkedTokenSource cancellation
                let token = pending.Token

                let running =
                    Task.Run<unit>(
                        Func<Task<unit>>(fun () ->
                            task {
                                if delayMs > 0 then
                                    do! Task.Delay(delayMs, token)
                                else
                                    token.ThrowIfCancellationRequested()

                                let paths = LocalPaths.find directory query token

                                do!
                                    enqueue token (fun () ->
                                        match referenceSearches.TryGetValue target with
                                        | true, (current, _) when obj.ReferenceEquals(current, pending) ->
                                            referenceSearches.Remove target |> ignore
                                            pending.Dispose()
                                            post (ClientEvent.PathsFound(id, paths))
                                        | _ -> ())
                            })
                    )

                referenceSearches[target] <- pending, running

                trackBackground running
            | ClientEffect.Send request ->
                match sender with
                | Some writer when writer.TrySend request -> ()
                | _ ->
                    post (
                        ClientEvent.Received(
                            Notification.Problem
                                { id = Some(Request.id request)
                                  session = None
                                  code = ProblemCode.Unavailable
                                  text = "Client send queue is full or closed; request was not sent." }
                        )
                    )
            | ClientEffect.Copy(target, text) -> copyWithConfirmation target None text ignore
            | ClientEffect.CopyFrameText text -> copyFrameText text
            | ClientEffect.CopySelection(key, snapshot) ->
                let target =
                    match key with
                    | ReaderKey.Channel cid -> cid
                    | ReaderKey.Conversation target
                    | ReaderKey.Panel(target, _, _) -> target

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

                shellTasks.RemoveAll(fun work -> work.IsCompleted) |> ignore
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
                        }))
            | ClientEffect.Reconnect ->
                if reconnect.CurrentCount = 0 then
                    reconnect.Release() |> ignore
            | ClientEffect.FocusNext -> app |> Option.iter _.FocusNext()
            | ClientEffect.NotifyAttention message ->
                app
                |> Option.iter (fun ui ->
                    ui.NotifyAttention(
                        "galatea",
                        message,
                        forceBell = (state.preferences.notifications = NotificationMode.Bell)
                    ))
            | ClientEffect.PanAvatar(width, height, dx, dy) ->
                match avatar, state.interaction.avatar with
                | Some(view, _), Some interaction ->
                    let camera = AvatarInteraction.applyToScene interaction Scene.initial
                    act (ClientAction.Avatar(AvatarAction.SetPan(view.Pan(width, height, dx, dy, camera))))
                | _ -> ()
            | ClientEffect.SavePreferences(id, updated) ->
                task {
                    let! result =
                        Task.Run(fun () ->
                            try
                                match preferencesPath with
                                | Some path -> ClientPreferences.save path updated
                                | None -> Error "Preferences file path is unavailable."
                            // boundary: Preference save failures must complete the pending edit on the UI loop.
                            with error ->
                                Error error.Message)

                    do! postAsync (ClientEvent.PreferencesSaved(id, result))
                }
                |> trackBackground
            | ClientEffect.ApplyAvatar target -> applyAvatar target
            | ClientEffect.RefreshAvatarOptions options ->
                avatar <- avatar |> Option.map (fun (view, _) -> view, options)
            | ClientEffect.ReloadCompanionPacks -> reloadCompanionPacks ()
            | ClientEffect.QuitAgent closeWindow -> requestQuitAgent closeWindow
            | ClientEffect.Quit -> requestExit ()

        let mutable lastSubscribedSession = None
        let mutable lastSubscribedChannel = None
        let mutable channelSubscriptionRequest = None

        let syncSubscription reconnected reopenedChannel =
            let sync (desired: string option) previous retry makeRequest onSent =
                if desired <> previous || (retry && desired.IsSome) then
                    let id = Guid.NewGuid().ToString("N")
                    let request = makeRequest id desired

                    match sender with
                    | Some writer when writer.TrySend request ->
                        onSent id desired
                        desired
                    | _ ->
                        disconnected connection "Could not synchronize live subscriptions."
                        previous
                else
                    previous

            if not state.connected then
                lastSubscribedSession <- None
                lastSubscribedChannel <- None
                channelSubscriptionRequest <- None
            else
                lastSubscribedSession <-
                    sync
                        (ClientState.desiredSubscription state)
                        lastSubscribedSession
                        reconnected
                        (fun id target -> Request.Subscribe(id, target))
                        (fun _ _ -> ())

                let retry =
                    reopenedChannel
                    && state.subscribedChannel.IsNone
                    && channelSubscriptionRequest.IsNone

                lastSubscribedChannel <-
                    sync
                        (ClientState.desiredChannelSubscription state)
                        lastSubscribedChannel
                        (reconnected || retry)
                        (fun id target -> Request.Channel(id, ChannelRequest.Subscribe target))
                        (fun id target -> channelSubscriptionRequest <- target |> Option.map (fun cid -> id, cid))

        let handle event =
            for id, reply in Option.toList shutdownReply do
                match event with
                | ClientEvent.Received(Notification.Quitting confirmed) when confirmed = id ->
                    reply.TrySetResult(Ok()) |> ignore
                | ClientEvent.Received(Notification.Problem problem) when problem.id = Some id ->
                    reply.TrySetResult(Error problem.text) |> ignore
                | ClientEvent.Disconnected reason ->
                    reply.TrySetResult(Error("Could not confirm shutdown. " + reason)) |> ignore
                | _ -> ()

            match event with
            | ClientEvent.Received(Notification.Problem problem) when exiting () ->
                match problem.id |> Option.bind state.pending.TryFind with
                | Some pending ->
                    match pending.request with
                    | Request.Message _
                    | Request.Channel(_, ChannelRequest.Post _) -> exitRejected <- true
                    | _ -> ()
                | None -> ()
            | _ -> ()

            let event =
                match event, channelSubscriptionRequest with
                | ClientEvent.Received(Notification.Channel(id, ChannelReply.Subscribed _)), Some(request, _) when
                    id = request
                    ->
                    channelSubscriptionRequest <- None
                    event
                | ClientEvent.Received(Notification.Problem problem), Some(id, cid) when problem.id = Some id ->
                    channelSubscriptionRequest <- None
                    ClientEvent.ChannelSubscriptionFailed(cid, problem)
                | _ -> event

            let connected = state.connected
            let channelOpenVersion = state.channelOpenVersion
            let effects = apply event

            match event with
            | ClientEvent.Act ClientAction.ReloadSettings -> reloadCompanionPacks ()
            | _ -> ()

            syncSubscription (not connected && state.connected) (channelOpenVersion <> state.channelOpenVersion)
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

                    publishAvatar ()
                    syncPulseActivity ()
                    invalidate ())

            sender <- Some(createSender connection)
            syncSubscription true false
            reloadCompanionPacks ()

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

        member _.Receive() =
            task {
                let mutable source = initialConnection

                while not lifetime.IsCancellationRequested do
                    let current = source

                    try
                        let mutable reading = true

                        while reading && not lifetime.IsCancellationRequested do
                            let! packet = current.Read cancellation

                            match packet with
                            | Some(Ok notification) ->
                                do!
                                    enqueue cancellation (fun () ->
                                        if obj.ReferenceEquals(current, connection) then
                                            post (ClientEvent.Received notification))
                            | Some(Error detail) ->
                                do! enqueue cancellation (fun () -> disconnected current detail)
                                reading <- false
                            | None ->
                                do! enqueue cancellation (fun () -> disconnected current "The connection closed.")
                                reading <- false
                    with
                    | :? OperationCanceledException -> ()
                    // boundary: Notification reader reports transport read failures through client disconnection state.
                    | error -> do! enqueue cancellation (fun () -> disconnected current error.Message)

                    if not lifetime.IsCancellationRequested then
                        let mutable connected = false

                        while not connected && not lifetime.IsCancellationRequested do
                            do! reconnect.WaitAsync cancellation

                            try
                                let! next = source.Reconnect cancellation

                                match next with
                                | Error detail ->
                                    do! postAsync (ClientEvent.Act(ClientAction.Notice("Reconnect failed: " + detail)))
                                | Ok next ->
                                    do!
                                        onLoop cancellation (fun () ->
                                            sender |> Option.iter _.Close()
                                            connection <- next
                                            sender <- Some(createSender next)
                                            post ClientEvent.Reconnected
                                            loadConfiguration ())

                                    source <- next
                                    connected <- true
                            with
                            | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                            // boundary: Reconnect loop reports unexpected connection setup faults as a UI notice.
                            | error ->
                                do!
                                    postAsync (
                                        ClientEvent.Act(ClientAction.Notice("Reconnect failed: " + error.Message))
                                    )
            }

        member private _.PrepareView(render, drawing) =
            preparedReaders <- Map.empty
            let struct (columns, lines) = device.Size
            let stagePalette = framePalette ()

            let companionBackdrop =
                match state.preferences.avatar, state.interaction.avatar with
                | None, Some interaction ->
                    (if drawing then
                         companion.RenderBackdrop(columns, lines, interaction, act, stagePalette)
                     else
                         companion.LayoutBackdrop(columns, lines, interaction, act))
                    |> Option.map (fun backdrop -> backdrop, companion.RenderDiagnostics(interaction, stagePalette))
                | _ -> None

            let framePalette =
                if state.preferences.avatar.IsSome || companionBackdrop.IsSome then
                    stagePalette
                else
                    palette

            app
            |> Option.iter (fun ui ->
                ui.Theme <- TerminalTheme.theme framePalette
                ui.SelectionStyle <- TerminalTheme.selectionStyle framePalette)

            let renderAvatar =
                avatar
                |> Option.map (fun (view, _) width height interaction ->
                    Some(
                        view.RenderBackdrop(width, height, interaction, act, framePalette),
                        view.RenderDiagnostics(interaction, framePalette)
                    ))
                |> Option.orElseWith (fun () -> companionBackdrop |> Option.map (fun backdrop _ _ _ -> Some backdrop))

            let companionDisplays =
                CellDisplay.Ordered
                |> List.map (fun mode -> mode, companion.NextDisplay mode)
                |> Map.ofList

            let nextCompanionCharacter =
                match state.preferences.avatar, state.interaction.avatar with
                | None,
                  Some { uiHidden = true
                         display = StageDisplay.Companion _ } -> companion.NextCharacter state
                | _ -> None

            let inputs: TerminalClientView.FrameInputs =
                { columns = columns
                  lines = lines
                  palette = framePalette
                  terminalLink =
                    match terminalCapabilities with
                    | Some caps when caps.Multiplexed -> Some "in tmux/screen"
                    | Some caps when caps.RemoteSession -> Some "over SSH/Mosh"
                    | _ -> None
                  pulse = pulseTick
                  dispatch = act

                  nextCompanionDisplay = fun mode -> companionDisplays[mode]
                  nextCompanionCharacter = nextCompanionCharacter
                  renderAvatar = renderAvatar }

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
                    themeFor =
                        (fun capabilities ->
                            let graphicsChanged =
                                terminalCapabilities
                                |> Option.forall (fun previous ->
                                    AvatarInteraction.graphicsCapabilitiesChanged previous capabilities)

                            terminalCapabilities <- Some capabilities
                            palette <- TerminalTheme.createForCapabilities capabilities
                            companion.ConfigureTerminal capabilities

                            match avatar with
                            | Some(value, opts) ->
                                value.ConfigureTerminal capabilities

                                if graphicsChanged then
                                    act (ClientAction.Avatar(AvatarInteraction.configureGraphics opts capabilities))
                            | None -> ()

                            TerminalTheme.theme (framePalette ())),
                    interaction = (fun () -> state.interaction.terminal),
                    // Frame preparation and input resolve focus and scroll positions.
                    // These owner-loop messages use the same pure transition without
                    // requesting another frame during preparation.
                    onInteractionChange = (fun value -> state <- ClientTransition.commitTerminal value state),
                    onCopyFrameText = copyFrameText,
                    pointerScope =
                        (fun () ->
                            struct (state.active,
                                    state.panel |> Option.map _.scope,
                                    state.interaction.omniPalette.IsSome,
                                    state.interaction.avatar
                                    |> Option.map (fun avatar -> struct (avatar.uiHidden, avatar.display)))
                            :> obj)
                )

            ui.AfterUpdate <-
                fun () ->
                    reconcileSize ()
                    publishAvatar ()

            ui.FocusChanged <- ClientEvent.TerminalFocusChanged >> post

            ui.UserActivity <-
                fun () ->
                    avatar |> Option.iter (fun (view, _) -> view.NotifyUserActivity())
                    companion.NotifyUserActivity()

            ui.FrameDrawn <-
                fun cells ->
                    avatar
                    |> Option.iter (fun (view, _) ->
                        view.PublishScrims(cells.Width, cells.Height, cells.GraphicsScrims))

            ui.FrameCompleted <- fun timing -> avatar |> Option.iter (fun (value, _) -> value.FrameCompleted timing)

            ui.BeforeFrame <-
                fun () ->
                    if firstFrame then
                        firstFrame <- false
                        state.preferences.avatar |> Option.iter (Some >> applyAvatar)

                    if Interlocked.Exchange(&pulsePending, 0) = 1 then
                        pulseTick <- pulseTick + 1
                        apply ClientEvent.Tick |> List.iter execute

                    publishAvatar ()

                    avatar
                    |> Option.bind (fun (value, _) -> value.BeforeFrame())
                    |> Option.iter (fun problem ->
                        clearAvatar ()
                        act (ClientAction.DisableAvatar problem))

                    companion.BeforeFrame() |> Option.iter (ClientAction.AvatarNotice >> act)

                    match companion.TakeDiscoveryWarningChange() with
                    | Some(CompanionDiscoveryWarning.Show warning) ->
                        let feedback = ClientFeedback.attention warning state.feedback
                        companionDiscoveryProgress <- feedback.progress
                        state <- { state with feedback = feedback }
                        syncConfirmationTimer ()
                    | Some CompanionDiscoveryWarning.Clear ->
                        match companionDiscoveryProgress, state.feedback.progress with
                        | Some previous, Some current when obj.ReferenceEquals(previous, current) ->
                            state <-
                                { state with
                                    feedback = { state.feedback with progress = None } }
                        | _ -> ()

                        companionDiscoveryProgress <- None
                    | None -> ()

            // A control that disappears hands focus to its region, then to the composer.
            ui.Fallback <- fun region targets -> ClientNavigation.fallback state region targets

            // Reader geometry derives from the arranged canvas bounds of this frame.
            ui.LayoutPrepared <-
                fun bounds ->
                    let targets = Set.add state.readerKey (preparedReaders |> Map.keys |> Set.ofSeq)

                    let layoutConversation (viewport: Rect) reader =
                        (ClientChrome.conversationLayout state viewport.Width viewport.Height reader).reader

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

        member _.Run(ui: UiApp, receive: Task<unit>) =
            task {
                try
                    focus (focusOrigin state).region
                    let uiRun = ui.RunAsync cancellation
                    ready.TrySetResult ui |> ignore
                    do! uiRun
                with
                | :? OperationCanceledException when cancellation.IsCancellationRequested -> ()
                // boundary: Client runtime captures UI failure so owned background tasks cancel and join before rethrowing.
                | error -> failure <- Some error

                stopped <- true
                cancelConfirmationTimer ()

                try
                    do! (companion :> IAsyncDisposable).DisposeAsync().AsTask()
                with
                | :? OperationCanceledException -> ()
                // boundary: Companion shutdown retains its fault while the runtime releases all remaining resources.
                | error ->
                    if failure.IsNone then
                        failure <- Some error

                sender |> Option.iter _.Close()

                lifetime.Cancel()

                takeAvatar ()
                |> Option.iter (fun value -> Task.Run(value.Dispose) |> trackBackground)

                for shell in shells.Values do
                    shell.Stop()

                for running in
                    (receive :> Task)
                    :: (Option.toList shutdownTask @ List.ofSeq shellTasks @ List.ofSeq backgroundTasks) do
                    try
                        do! running
                    with
                    | :? OperationCanceledException -> ()
                    // boundary: Shutdown joins every owned client task and retains the first non-cancellation fault.
                    | error ->
                        if failure.IsNone then
                            failure <- Some error

                for pending, _ in referenceSearches.Values do
                    pending.Dispose()

                referenceSearches.Clear()
                pulseWake.Dispose()

                for path in ownedAttachments.Keys do
                    match deleteAttachment path with
                    | Error error when failure.IsNone -> failure <- Some error
                    | _ -> ()

                if not (obj.ReferenceEquals(connection, initialConnection)) then
                    do! connection.Close()

                match failure with
                | Some error -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
                | None -> ()
            }

        member _.State = state
        member _.Act action = act action
