namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Diagnostics
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess>]
[<NoComparison>]
type internal UiRunPhase =
    | Starting
    | Running of occupancy: obj
    | Suspended
    | Stopping

type internal UiRun() =
    [<VolatileField>]
    let mutable suspension: (CancellationToken -> Task<unit -> unit>) option = None

    member val Inbox = new UiMailbox()
    member val Cancellation = new CancellationTokenSource()
    member val Phase = UiRunPhase.Starting with get, set

    member this.Running =
        match this.Phase with
        | UiRunPhase.Running _ -> true
        | _ -> false

    member _.Suspension
        with get () = suspension
        and set value = suspension <- value

    member val CancellationCompletion = Task.CompletedTask with get, set

type internal TerminalModeState() =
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
        Render: unit -> PreparedTerminalFrame<'Layout>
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
        modes: TerminalModeState,
        presentation: TerminalPresentation<'Layout>,
        callbacks: TerminalRunCallbacks<'Layout>,
        acquireRun: CancellationToken -> UiRun,
        activateRun: UiRun -> unit,
        requestStop: UiRun -> unit,
        releaseRun: UiRun -> Task<unit>
    ) =
    let mutable lastAttention = None
    let attentionInterval = TimeSpan.FromSeconds 2.

    let attentionDelay () =
        match lastAttention with
        | Some sent -> max TimeSpan.Zero (attentionInterval - Stopwatch.GetElapsedTime(sent))
        | None -> TimeSpan.Zero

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
            use stop = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation.Token)

            let stopTerminal () =
                if run.Suspension.IsNone then
                    requestStop run

                stop.CancelAsync()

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
                let frame = callbacks.Render()

                presentation.SubmitFrame(writer, frame, stop.Token, outputReady)
                |> Option.iter callbacks.FrameCompleted

                frame.Output.Length > 0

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
                                            originalModes
                                            modes.ManagesColorUpdates
                                            modes.PushedKeyboard
                                            presentation.ManagedCursorColor

                                    try
                                        let! _ = writer.WriteTextAsync(restore, cleanup.Token)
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
                    let! _ = write TerminalCapabilities.saveModes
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
                        TerminalCapabilities.probe inbox buffered writer originalModes stop.Token

                    if not finishRequested then
                        let! _ = write (TerminalCapabilities.enterModes originalModes)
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

                        if run.Suspension.IsNone then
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

                    while not finished
                          && run.Suspension.IsNone
                          && not run.Cancellation.IsCancellationRequested do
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
                                  && run.Suspension.IsNone
                                  && not run.Cancellation.IsCancellationRequested do
                                if callbacks.Dispatch(nextInput ()) then
                                    inputChanged <- true

                                handled <- handled + 1

                            if inputChanged then
                                dirty <- true

                                // Reconcile the input owner's selection before a posted update can change it again.
                                if run.Suspension.IsNone && not run.Cancellation.IsCancellationRequested then
                                    callbacks.PrepareLayout()

                            callbacks.AfterUpdate()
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
                    | Some primary -> primary.SourceException.Data["Terminal stop"] <- error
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

                        match run.Suspension with
                        | Some work when not token.IsCancellationRequested ->
                            let! applyResult = this.RunSuspended(run, buffered, work)
                            run.Suspension <- None
                            resume <- Some applyResult
                        | _ -> running <- false
                with :? OperationCanceledException when run.Cancellation.IsCancellationRequested ->
                    ()
            finally
                while buffered.Count > 0 do
                    (buffered.Dequeue() :> IDisposable).Dispose()
        }
