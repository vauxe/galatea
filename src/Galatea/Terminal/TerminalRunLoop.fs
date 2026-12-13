namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Diagnostics
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess>]
[<NoEquality; NoComparison>]
type private UiRunPhase =
    | Starting
    | Running of occupancy: obj
    | Suspended of (CancellationToken -> Task<unit -> unit>)
    | Stopping

type private UiRun() =
    [<VolatileField>]
    let mutable phase = UiRunPhase.Starting

    member val Inbox = new UiMailbox()
    member val Cancellation = new CancellationTokenSource()

    member _.Phase
        with get () = phase
        and set value = phase <- value

    member this.Running =
        match this.Phase with
        | UiRunPhase.Running _ -> true
        | _ -> false

    member _.Stopping =
        match phase with
        | UiRunPhase.Stopping -> true
        | _ -> false

    member val CancellationCompletion = Task.CompletedTask with get, set

type private TerminalModeState() =
    [<VolatileField>]
    let mutable capabilities: TerminalCapabilities option = None

    member _.Capabilities
        with get () = capabilities
        and set value = capabilities <- value

    member val QueryColors = false with get, set
    member val QueryCellPixels = false with get, set
    member val EnableColorUpdates = false with get, set
    member val PushedKeyboard = false with get, set
    member val ManagesColorUpdates = false with get, set

[<NoEquality; NoComparison>]
type internal TerminalRunCallbacks<'Layout> =
    {
        Starting: unit -> unit
        Stopped: unit -> unit
        ClearSelection: unit -> unit
        Render: unit -> Frame * 'Layout * int64
        PrepareLayout: unit -> unit
        Dispatch: InputEvent -> bool
        AfterUpdate: unit -> unit
        FrameCompleted: UiFrameTiming -> unit
        CapabilitiesChanged: TerminalCapabilities -> unit
    }

type internal TerminalRunLoop<'Layout>
    (
        device: ITerminalDevice,
        environment: string -> string option,
        frameInterval: TimeSpan,
        noAltScreen: bool,
        presentation: TerminalPresentation<'Layout>,
        callbacks: TerminalRunCallbacks<'Layout>
    ) =
    let lifecycleGate = Lock()
    let mutable currentRun: UiRun option = None

    let acquireRun (cancellation: CancellationToken) =
        Galatea.Sync.withLock lifecycleGate (fun () ->
            if currentRun.IsSome then
                invalidOp "The terminal already has a starting, running, or stopping run."

            cancellation.ThrowIfCancellationRequested()

            let run = UiRun()

            currentRun <- Some run
            run)

    let requestStopLocked (run: UiRun) =
        match currentRun with
        | Some active when obj.ReferenceEquals(active, run) && not run.Stopping ->
            run.Inbox.CloseClipboard()
            run.Phase <- UiRunPhase.Stopping
            // The token changes synchronously; callbacks execute outside this lock.
            run.CancellationCompletion <- run.Cancellation.CancelAsync()
        | _ -> ()

    let requestStop run =
        Galatea.Sync.withLock lifecycleGate (fun () -> requestStopLocked run)

    let activateRun (run: UiRun) =
        Galatea.Sync.withLock lifecycleGate (fun () ->
            run.Cancellation.Token.ThrowIfCancellationRequested()
            run.Phase <- UiRunPhase.Running(obj ()))

    let releaseRun run =
        task {
            requestStop run

            try
                do! run.CancellationCompletion
            finally
                Galatea.Sync.withLock lifecycleGate (fun () ->
                    try
                        (run.Inbox :> IDisposable).Dispose()
                        run.Cancellation.Dispose()
                    finally
                        currentRun <- None)
        }

    let modes = TerminalModeState()

    let dispatch event =
        let updateCapabilities update =
            for current in Option.toList modes.Capabilities do
                let next = update current

                if next <> current then
                    modes.Capabilities <- Some next
                    callbacks.CapabilitiesChanged next
                    presentation.Reset()

        match event with
        | Reply(ColorSchemeChanged _) ->
            let supportsUpdates =
                modes.Capabilities
                |> Option.bind _.ColorUpdateMode
                |> Option.exists (function
                    | ModeSetting.Enabled
                    | ModeSetting.Disabled
                    | ModeSetting.PermanentlyEnabled -> true
                    | _ -> false)

            if supportsUpdates then
                modes.QueryColors <- true

            true
        | Reply(ModeReport(2031, setting) as reply) ->
            updateCapabilities (fun current -> TerminalCapabilities.applyReply current reply)

            if setting = ModeSetting.Disabled && not modes.ManagesColorUpdates then
                modes.ManagesColorUpdates <- true
                modes.EnableColorUpdates <- true

            true
        | Reply((CellPixelSize _ | DeviceAttributes _ | TerminalName _ | KittyGraphicsSupported) as reply) ->
            updateCapabilities (fun current ->
                TerminalCapabilities.applyReply current reply
                |> TerminalCapabilities.resolveOutput environment)

            true
        | Reply(ColorReport _ as reply) ->
            updateCapabilities (fun current -> TerminalCapabilities.applyReply current reply)
            true
        | _ -> callbacks.Dispatch event

    let mutable lastAttention = None
    let attentionInterval = TimeSpan.FromSeconds 2.

    let attentionDelay () =
        match lastAttention with
        | Some sent -> max TimeSpan.Zero (attentionInterval - Stopwatch.GetElapsedTime(sent))
        | None -> TimeSpan.Zero

    let activeInbox () =
        Galatea.Sync.withLock lifecycleGate (fun () ->
            match currentRun with
            | Some run when not run.Stopping -> Some run.Inbox
            | _ -> None)

    member _.ClipboardWriter =
        let occupancy =
            Galatea.Sync.withLock lifecycleGate (fun () -> currentRun |> Option.map _.Phase)

        fun text (cancellation: CancellationToken) ->
            match occupancy with
            | Some(UiRunPhase.Running owner) ->
                if cancellation.IsCancellationRequested then
                    Task.FromResult(Error "Terminal copy cancelled.")
                else
                    match TerminalCapabilities.clipboardControl environment text with
                    | Error reason -> Task.FromResult(Error reason)
                    | Ok control ->
                        Galatea.Sync.withLock lifecycleGate (fun () ->
                            currentRun
                            |> Option.bind (fun run ->
                                match run.Phase with
                                | UiRunPhase.Running active when obj.ReferenceEquals(active, owner) -> Some run.Inbox
                                | _ -> None)
                            |> function
                                | Some inbox -> inbox.WriteClipboardAsync(control, cancellation)
                                | None -> Task.FromResult(Error "Terminal is not available for copying."))
            | _ -> Task.FromResult(Error "Terminal is not available for copying.")

    member this.NotifyAttention(applicationId, message, forceBell) =
        activeInbox ()
        |> Option.iter (fun mailbox ->
            let protocol =
                if forceBell then
                    NotificationProtocol.Bell
                else
                    TerminalCapabilities.notificationProtocol environment this.Capabilities.Name

            mailbox.NotifyAttention(TerminalCapabilities.formatNotification applicationId protocol message))

    member _.Invalidate() =
        Galatea.Sync.withLock lifecycleGate (fun () ->
            match currentRun with
            | Some run when not run.Stopping -> run.Inbox.Signal UiSignal.Invalidate
            | _ -> ())

    member _.TryPost action =
        Galatea.Sync.withLock lifecycleGate (fun () ->
            match currentRun with
            | Some run when not run.Stopping -> run.Inbox.TryPost action
            | _ -> false)

    member _.PostAsync(action, cancellation) =
        match activeInbox () with
        | Some inbox -> inbox.PostAsync(action, cancellation)
        | None -> Task.FromResult false

    member _.Stop() =
        Galatea.Sync.withLock lifecycleGate (fun () -> currentRun |> Option.iter requestStopLocked)

    member _.Capabilities =
        modes.Capabilities |> Option.defaultValue TerminalCapabilities.Unknown

    member _.Running =
        Galatea.Sync.withLock lifecycleGate (fun () -> currentRun |> Option.exists _.Running)

    member _.Suspend work =
        Galatea.Sync.withLock lifecycleGate (fun () ->
            match currentRun with
            | Some run when run.Running ->
                run.Inbox.CloseClipboard()
                run.Phase <- UiRunPhase.Suspended work
                run.Inbox.Signal UiSignal.Invalidate
                true
            | _ -> false)

    member private _.RunSuspended(run: UiRun, buffered: Queue<UiDelivery>, work) =
        task {
            let inbox = run.Inbox
            let token = run.Cancellation.Token
            // The terminal reader has stopped. Discard its remaining input before re-entering raw mode.
            inbox.DrainTo buffered
            token.ThrowIfCancellationRequested()
            let editing: Task<unit -> unit> = work token

            try
                while buffered.Count > 0 || not editing.IsCompleted do
                    token.ThrowIfCancellationRequested()
                    inbox.TakeSignals() |> ignore

                    let next =
                        if buffered.Count > 0 then
                            Some(buffered.Dequeue())
                        else
                            inbox.TryTake()

                    match next with
                    | Some delivery ->
                        use _delivery = delivery

                        match delivery.Message with
                        | Run action ->
                            action ()
                            callbacks.AfterUpdate()
                        | Input _
                        | Finish -> ()
                    | None ->
                        use wait = CancellationTokenSource.CreateLinkedTokenSource token
                        let! _ = Task.WhenAny(editing :> Task, inbox.WaitAsync wait.Token)
                        wait.Cancel()
            // boundary: A failed callback cancels and joins the editor before releasing terminal ownership.
            with error ->
                requestStop run
                do! (editing :> Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing)
                ExceptionDispatchInfo.Throw error

            return! editing
        }

    member private _.RunTerminal(run: UiRun, buffered: Queue<UiDelivery>, resume: (unit -> unit) option) =
        task {
            lastAttention <- None
            callbacks.Starting()

            let inbox = run.Inbox
            use stop = new CancellationTokenSource()

            // Both stop paths await the same cancellation so input faults reach this run's cleanup.
            let stopInput = lazy (stop.CancelAsync())

            use _stopInput =
                run.Cancellation.Token.Register(fun () -> stopInput.Value |> ignore)

            let stopTerminal () =
                match run.Phase with
                | UiRunPhase.Suspended _ -> ()
                | _ -> requestStop run

                stopInput.Value

            let mutable dispatching: UiDelivery option = None
            let mutable reader: Task = Task.CompletedTask
            use _resize = device.Resized.Subscribe(fun () -> inbox.Signal UiSignal.Resize)
            let mutable entered = false
            let mutable startAttempted = false
            let originalModes = Dictionary<int, ModeSetting>()
            modes.ManagesColorUpdates <- false
            modes.QueryColors <- false
            modes.QueryCellPixels <- false
            modes.EnableColorUpdates <- false

            let writeOutput =
                match device with
                | :? ITerminalOutputDevice as native -> native.WriteOutput
                | _ -> fun (output: TerminalOutput, token) -> device.Write(output.AsText(), token)

            use writer = new TerminalWriter(writeOutput)
            let write text = writer.WriteTextAsync(text, stop.Token)
            let outputReady () = inbox.Signal UiSignal.OutputReady

            let draw () =
                let frame, layout, startedAt = callbacks.Render()

                let timing =
                    presentation.SubmitFrame(
                        writer,
                        modes.Capabilities.Value.Output,
                        frame,
                        layout,
                        startedAt,
                        stop.Token,
                        outputReady
                    )

                timing |> Option.iter callbacks.FrameCompleted
                timing.IsNone

            let mutable failure: ExceptionDispatchInfo option = None

            let cleanup =
                { new IAsyncDisposable with
                    member _.DisposeAsync() =
                        ValueTask(
                            task {
                                dispatching |> Option.iter (fun delivery -> (delivery :> IDisposable).Dispose())
                                do! presentation.JoinPendingAsync()

                                use cleanup = new CancellationTokenSource(TimeSpan.FromMilliseconds 250.)

                                if entered then
                                    let restore =
                                        TerminalCapabilities.leaveModes
                                            noAltScreen
                                            originalModes
                                            modes.ManagesColorUpdates
                                            modes.PushedKeyboard
                                            presentation.ManagedCursorColor

                                    try
                                        let! _ =
                                            writer.WriteTextAsync(
                                                (if noAltScreen then "\u001b[9999;1H\r\n" else "") + restore,
                                                cleanup.Token
                                            )

                                        ()
                                    // boundary: Best-effort terminal mode restore; the device may already be gone.
                                    with _ ->
                                        ()

                                presentation.CursorRestored()
                                modes.ManagesColorUpdates <- false
                                modes.PushedKeyboard <- false
                            }
                        )
                }

            try
                try
                    run.Cancellation.Token.ThrowIfCancellationRequested()
                    startAttempted <- true
                    device.Start()
                    run.Cancellation.Token.ThrowIfCancellationRequested()
                    entered <- true
                    let! _ = write (TerminalCapabilities.saveModes noAltScreen)
                    ()

                    let mutable readerError: exn option = None

                    reader <-
                        task {
                            let decoder = InputDecoder()

                            try
                                let mutable reading = true

                                while reading && not stop.IsCancellationRequested do
                                    let read = device.Read stop.Token

                                    // An ambiguous Escape prefix becomes a key after a short quiet period.
                                    let! ready =
                                        if decoder.HasAmbiguousEscape then
                                            task {
                                                use delay = CancellationTokenSource.CreateLinkedTokenSource stop.Token
                                                let! ready = Task.WhenAny(read, Task.Delay(30, delay.Token))
                                                delay.Cancel()
                                                return ready
                                            }
                                        else
                                            Task.FromResult(read :> Task)

                                    if not (obj.ReferenceEquals(ready, read)) then
                                        do! inbox.SendInputAsync(decoder.Flush(), stop.Token)

                                    let! bytes = read

                                    if bytes.Length > 8192 then
                                        invalidOp "Terminal device returned more than 8192 input bytes."

                                    if bytes.Length = 0 then
                                        reading <- false
                                        do! inbox.FinishInputAsync(stop.Token)
                                    else
                                        match decoder.Feed(ReadOnlySpan bytes) with
                                        | [] -> ()
                                        | events -> do! inbox.SendInputAsync(events, stop.Token)
                            with
                            | :? OperationCanceledException when stop.IsCancellationRequested -> ()
                            // boundary: Input reader task records terminal read faults and wakes the UI loop to exit.
                            | error ->
                                readerError <- Some error
                                do! inbox.FinishInputAsync(stop.Token)
                        }

                    let! found, finishRequested =
                        TerminalCapabilities.probe noAltScreen inbox buffered writer originalModes stop.Token

                    if not finishRequested then
                        let reserve =
                            if noAltScreen then
                                let struct (_, height) = device.Size
                                String('\n', max 1 height)
                            else
                                ""

                        let! _ = write (TerminalCapabilities.enterModes noAltScreen originalModes + reserve)
                        ()

                    let current = TerminalCapabilities.resolveOutput environment found
                    modes.Capabilities <- Some current
                    callbacks.CapabilitiesChanged current

                    if not finishRequested && current.ColorUpdateMode = Some ModeSetting.Disabled then
                        modes.ManagesColorUpdates <- true
                        let! _ = write TerminalCapabilities.enableColorUpdates
                        ()

                    if
                        not finishRequested
                        && current.KeyboardFlags.IsSome
                        && TerminalCapabilities.keyboardAllowed environment
                    then
                        let! _ = write TerminalCapabilities.pushKeyboard
                        ()
                        modes.PushedKeyboard <- true

                    presentation.Reset()

                    let mutable lastFrame = ValueNone

                    let drawFrame () =
                        let started = Stopwatch.GetTimestamp()

                        if draw () then
                            lastFrame <- ValueSome started

                    let elapsedSinceFrame () =
                        match lastFrame with
                        | ValueSome started -> Stopwatch.GetElapsedTime(started).TotalMilliseconds
                        | ValueNone -> frameInterval.TotalMilliseconds

                    if not finishRequested then
                        activateRun run

                        resume
                        |> Option.iter (fun applyResult ->
                            inbox.DrainTo buffered

                            // Apply pending callbacks before the result and any new terminal input.
                            for _ in 1 .. buffered.Count do
                                let delivery = buffered.Dequeue()

                                match delivery.Message with
                                | Run action ->
                                    use _delivery = delivery
                                    run.Cancellation.Token.ThrowIfCancellationRequested()
                                    action ()
                                    callbacks.AfterUpdate()
                                | _ -> buffered.Enqueue delivery

                            run.Cancellation.Token.ThrowIfCancellationRequested()
                            applyResult ())

                        if run.Running then
                            drawFrame ()

                    let mutable writingAttention = false
                    let mutable finished = finishRequested
                    let mutable dirty = false
                    let mutable pendingInput: InputEvent list = []
                    let mutable pendingText: (string * int) option = None

                    let handle (delivery: UiDelivery) =
                        match delivery.Message with
                        | Input events ->
                            pendingInput <- events
                            dispatching <- Some delivery
                        | Run action ->
                            try
                                action ()
                                dirty <- true
                                callbacks.AfterUpdate()
                            finally
                                (delivery :> IDisposable).Dispose()
                        | Finish ->
                            (delivery :> IDisposable).Dispose()
                            finished <- true

                    let finishInput () =
                        if pendingText.IsNone && pendingInput.IsEmpty then
                            dispatching |> Option.iter (fun delivery -> (delivery :> IDisposable).Dispose())
                            dispatching <- None

                    let nextInput () =
                        let direct =
                            match pendingText with
                            | Some _ -> None
                            | None ->
                                let event = pendingInput.Head
                                pendingInput <- pendingInput.Tail

                                match event with
                                | TextInput text when text.Length > 1024 ->
                                    pendingText <- Some(text, 0)
                                    None
                                | _ -> Some event

                        match direct with
                        | Some event -> event
                        | None ->
                            let text, start = pendingText.Value
                            // Keep the source string and advance by offsets, so
                            // very large input never copies its remaining suffix.
                            let mutable finish = start

                            while finish < text.Length && finish - start < 1024 do
                                finish <- finish + Globalization.StringInfo.GetNextTextElementLength(text, finish)

                            pendingText <- if finish < text.Length then Some(text, finish) else None
                            TextInput(text.Substring(start, finish - start))

                    while not finished && run.Running && not run.Cancellation.IsCancellationRequested do
                        // Control notifications bypass queued input and posted work.
                        let signals = inbox.TakeSignals()

                        if signals &&& UiSignal.Resize <> UiSignal.None then
                            callbacks.ClearSelection()
                            presentation.Reset()

                            if modes.Capabilities |> Option.exists _.CellPixels.IsSome then
                                modes.QueryCellPixels <- true

                            dirty <- true
                            callbacks.AfterUpdate()

                        if signals &&& UiSignal.Invalidate <> UiSignal.None then
                            dirty <- true

                        presentation.Poll() |> Option.iter callbacks.FrameCompleted

                        if writingAttention && presentation.IsIdle then
                            writingAttention <- false
                            lastAttention <- Some(Stopwatch.GetTimestamp())

                        let elapsed = elapsedSinceFrame ()

                        if
                            presentation.IsIdle
                            && (modes.QueryColors || modes.QueryCellPixels || modes.EnableColorUpdates)
                        then
                            let control =
                                TerminalCapabilities.refreshQueries
                                    modes.QueryColors
                                    modes.QueryCellPixels
                                    modes.EnableColorUpdates

                            modes.QueryColors <- false
                            modes.QueryCellPixels <- false
                            modes.EnableColorUpdates <- false
                            presentation.SubmitControl(writer, control, stop.Token, outputReady)

                        if presentation.IsIdle then
                            match inbox.TakeClipboard() with
                            | Some(control, settle) ->
                                presentation.SubmitClipboard(
                                    writer,
                                    control,
                                    stop.Token,
                                    settle,
                                    outputReady,
                                    fun () -> dirty <- true
                                )
                            | None -> ()

                        if presentation.IsIdle && attentionDelay () = TimeSpan.Zero then
                            match inbox.TakeAttention() with
                            | Some control ->
                                presentation.SubmitControl(writer, control, stop.Token, outputReady)
                                writingAttention <- true
                            | None -> ()

                        if presentation.IsIdle && dirty && elapsed >= frameInterval.TotalMilliseconds then
                            drawFrame ()
                            dirty <- false

                        if pendingText.IsSome || not pendingInput.IsEmpty then
                            let started = Stopwatch.GetTimestamp()
                            let mutable handled = 0
                            let mutable inputChanged = false

                            while (pendingText.IsSome || not pendingInput.IsEmpty)
                                  && handled < 64
                                  && Stopwatch.GetElapsedTime(started).TotalMilliseconds < 8.
                                  && run.Running
                                  && not run.Cancellation.IsCancellationRequested do
                                if dispatch (nextInput ()) then
                                    inputChanged <- true

                                handled <- handled + 1

                            callbacks.AfterUpdate()

                            if inputChanged then
                                dirty <- true

                                // Reconcile the input owner's selection before a posted update can change it again.
                                if run.Running && not run.Cancellation.IsCancellationRequested then
                                    callbacks.PrepareLayout()

                        else
                            finishInput ()

                            let next =
                                if buffered.Count > 0 then
                                    Some(buffered.Dequeue())
                                else
                                    inbox.TryTake()

                            match next with
                            | Some delivery -> handle delivery
                            | None ->
                                let delay =
                                    if presentation.IsIdle then
                                        [
                                            if dirty then
                                                TimeSpan.FromMilliseconds(
                                                    max 0. (frameInterval.TotalMilliseconds - elapsedSinceFrame ())
                                                )
                                            if inbox.HasAttention then
                                                attentionDelay ()
                                        ]
                                        |> List.sort
                                        |> List.tryHead
                                    else
                                        None

                                match delay with
                                | Some remaining ->
                                    use delayCancel = CancellationTokenSource.CreateLinkedTokenSource stop.Token

                                    let! _ =
                                        Task.WhenAny(
                                            inbox.WaitAsync(delayCancel.Token),
                                            Task.Delay(remaining, delayCancel.Token)
                                        )

                                    delayCancel.Cancel()
                                | None -> do! inbox.WaitAsync stop.Token

                        finishInput ()

                    do! stopTerminal ()
                    do! reader
                    readerError |> Option.iter ExceptionDispatchInfo.Throw
                with
                | :? OperationCanceledException when run.Cancellation.IsCancellationRequested -> ()
                // boundary: UI event loop captures primary failure so reader stop and terminal restore run first.
                | error -> failure <- Some(ExceptionDispatchInfo.Capture error)

                try
                    do! stopTerminal ()

                    // Input must stop before a handoff or a later run can reuse the device.
                    try
                        do! reader
                    // boundary: The reader failure surfaces through captured failure; shutdown only joins the reader.
                    with _ ->
                        ()
                // boundary: Restore terminal output even if stopping input fails.
                with error ->
                    match failure with
                    | Some primary when not (obj.ReferenceEquals(primary.SourceException, error)) ->
                        primary.SourceException.Data["Terminal stop"] <- error
                    | Some _ -> ()
                    | None -> failure <- Some(ExceptionDispatchInfo.Capture error)

                do! cleanup.DisposeAsync()
                failure |> Option.iter (fun error -> error.Throw())
            finally
                try
                    if startAttempted then
                        device.Stop()
                finally
                    callbacks.Stopped()
        }

    member this.RunAsync(cancellation: CancellationToken) : Task =
        task {
            let run = acquireRun cancellation

            use _run =
                { new IAsyncDisposable with
                    member _.DisposeAsync() = ValueTask(releaseRun run)
                }

            let buffered = Queue<UiDelivery>()

            try
                try
                    use _externalCancellation = cancellation.Register(fun () -> requestStop run)
                    let token = run.Cancellation.Token
                    let mutable resume = None
                    let mutable running = true

                    while running && not token.IsCancellationRequested do
                        do! this.RunTerminal(run, buffered, resume)

                        match run.Phase with
                        | UiRunPhase.Suspended work when not token.IsCancellationRequested ->
                            let! applyResult = this.RunSuspended(run, buffered, work)

                            resume <-
                                Galatea.Sync.withLock lifecycleGate (fun () ->
                                    match run.Phase with
                                    | UiRunPhase.Suspended _ ->
                                        run.Phase <- UiRunPhase.Starting
                                        Some applyResult
                                    | _ -> None)

                            running <- resume.IsSome
                        | _ -> running <- false
                with :? OperationCanceledException when run.Cancellation.IsCancellationRequested ->
                    ()
            finally
                while buffered.Count > 0 do
                    (buffered.Dequeue() :> IDisposable).Dispose()
        }
