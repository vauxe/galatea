namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Diagnostics
open System.Threading
open System.Threading.Tasks

/// Runs an element view on a terminal: draws frames when state changes and
/// dispatches input to the focused element and its ancestors.
///
/// All handlers and the view run on one loop. Other threads use `Post` or
/// `Invalidate`. `RunAsync` restores the terminal on exit. A suspension releases
/// the device while posted actions continue on the loop.
type UiApp
    (
        device: ITerminalDevice,
        view: unit -> Element,
        ?themeFor: TerminalCapabilities -> Theme,
        ?frameView: unit -> Element,
        ?environment: string -> string option,
        ?gate: obj,
        ?interaction: unit -> UiInteractionState,
        ?onInteractionChange: UiInteractionState -> unit,
        ?frameInterval: TimeSpan,
        ?onCopyFrameText: string -> unit,
        ?pointerScope: unit -> obj
    ) =
    static let defaultFrameInterval = TimeSpan.FromMilliseconds 16.

    let validateFrameInterval (interval: TimeSpan) =
        if interval < TimeSpan.Zero || interval > TimeSpan.FromSeconds 1. then
            invalidArg "frameInterval" "Frame interval must be between zero and one second."

    let frameInterval = defaultArg frameInterval defaultFrameInterval

    do validateFrameInterval frameInterval

    let themeFor = defaultArg themeFor (fun _ -> Theme.Plain)
    let gate = defaultArg gate (obj ())

    let mutable fallback: string -> FocusTarget list -> FocusTarget option =
        fun _ _ -> None

    let mutable windowFocused = true
    let mutable focusChanged: bool -> unit = ignore
    let mutable afterUpdate: unit -> unit = ignore
    let mutable userActivity: unit -> unit = ignore
    let mutable frameDrawn: CellBuffer -> unit = ignore
    let mutable frameCompleted: UiFrameTiming -> unit = ignore
    let mutable compositionSequence = 0L
    let mutable frameCommitted: (UiFrameTiming * PresentedLayout -> unit) option = None
    let mutable beforeFrame: unit -> unit = ignore
    let mutable layoutPrepared: (string -> Rect option) -> unit = ignore
    let mutable localInteraction = UiInteractionState.Empty
    let interaction = defaultArg interaction (fun () -> localInteraction)

    let publishInteraction =
        defaultArg onInteractionChange (fun next -> localInteraction <- next)

    let updateInteraction change =
        let current = interaction ()
        let next = change current

        if next <> current then
            publishInteraction next

    let updateFocus (change: UiInteractionState -> UiInteractionState) =
        updateInteraction (fun state ->
            let next = change state

            if next.FocusedKey <> state.FocusedKey || next.FocusedRegion <> state.FocusedRegion then
                { next with
                    View = next.View.ClearManualScrolls()
                }
            else
                next)

    let environment = TerminalCapabilities.environment device environment

    let lifecycleGate = obj ()
    let mutable currentRun: UiRun option = None

    let acquireRun (cancellation: CancellationToken) =
        lock lifecycleGate (fun () ->
            if currentRun.IsSome then
                invalidOp "The terminal already has a starting, running, or stopping run."

            cancellation.ThrowIfCancellationRequested()

            let run =
                {
                    Inbox = new UiMailbox()
                    Cancellation = new CancellationTokenSource()
                    Phase = UiRunPhase.Starting
                    Suspension = None
                    CancellationCompletion = Task.CompletedTask
                }

            currentRun <- Some run
            run)

    let requestStop run =
        lock lifecycleGate (fun () ->
            match currentRun with
            | Some active when obj.ReferenceEquals(active, run) && run.Phase <> UiRunPhase.Stopping ->
                run.Inbox.CloseClipboard()
                run.Phase <- UiRunPhase.Stopping
                // The token changes synchronously; callbacks execute outside this lock.
                run.CancellationCompletion <- run.Cancellation.CancelAsync()
            | _ -> ())

    let activateRun run =
        lock lifecycleGate (fun () ->
            run.Cancellation.Token.ThrowIfCancellationRequested()
            run.Phase <- UiRunPhase.Running(obj ()))

    let releaseRun run =
        task {
            requestStop run

            try
                do! run.CancellationCompletion
            finally
                lock lifecycleGate (fun () ->
                    try
                        (run.Inbox :> IDisposable).Dispose()
                        run.Cancellation.Dispose()
                    finally
                        currentRun <- None)
        }

    let modes = TerminalModeState()
    let mutable theme = Theme.Plain
    let mutable focusRequest: (FocusTarget list -> FocusTarget option) option = None
    let mutable arranged: Arranged option = None
    // Pointer coordinates describe the frame the user could see, even when
    // earlier queued input has prepared a newer, unpainted keyboard view.
    let presentation = TerminalPresentation<PresentedLayout>()
    let mutable pointerView: UiViewState option = None

    let inputView () =
        pointerView |> Option.defaultWith (fun () -> (interaction ()).View)

    let mutable targets: FocusTarget list = []
    let bindings = Dictionary<Arranged, Bindings>(HashIdentity.Reference)

    let chain () =
        match arranged with
        | None -> []
        | Some root ->
            match UiLayout.path (interaction ()).FocusedKey root with
            | Some path -> path
            | None -> [ root ]

    let move direction =
        updateFocus (UiFocus.move direction targets)

    let focusControl =
        { new IFocusControl with
            member _.FocusNext() = move 1
            member _.FocusPrevious() = move -1

            member _.FocusVertical delta =
                updateFocus (UiFocus.moveVertical delta targets)

            member _.FocusHorizontal delta =
                updateFocus (UiFocus.moveHorizontal delta targets)

            member _.Focus key =
                updateFocus (fun state -> { state with FocusedKey = key })
        }

    let bindingsFor (node: Arranged) =
        match bindings.TryGetValue node with
        | true, existing -> existing
        | _ ->
            let created = Bindings(focusControl, node.Bounds)
            UiDefaults.bind view interaction inputView updateInteraction node created

            for configure in node.Element.Configure do
                configure created

            bindings[node] <- created
            created

    let resolveFocus root =
        targets <- UiLayout.focusables (UiFocus.scopeOf root) ""
        let requested = focusRequest |> Option.bind (fun request -> request targets)
        let resolve = UiFocus.resolve targets requested fallback

        if requested.IsSome then
            updateFocus resolve
            focusRequest <- None
        else
            updateInteraction resolve

    let prepareView view =
        lock gate (fun () ->
            let struct (width, height) = device.Size
            let width, height = max 1 width, max 1 height

            let bounds =
                {
                    X = 0
                    Y = 0
                    Width = width
                    Height = height
                }

            let element = view ()

            let before = interaction ()
            let first = UiLayout.arrange before.View before.FocusedKey element bounds bounds
            resolveFocus first
            let after = interaction ()

            // Re-arrange when focus moved so a scrolling area and focus-dependent views reflect it.
            let root =
                if
                    after.FocusedKey <> before.FocusedKey
                    || after.FocusedRegion <> before.FocusedRegion
                then
                    let refreshed = view ()
                    let state = interaction ()
                    UiLayout.arrange state.View state.FocusedKey refreshed bounds bounds
                else
                    first

            updateInteraction (fun state ->
                { state with
                    View = UiPrepare.update state.View root
                })

            arranged <- Some root

            layoutPrepared (fun key ->
                UiLayout.tryFind (fun node -> node.Element.Key = key) root
                |> Option.map _.Bounds)

            bindings.Clear()
            root, width, height)

    let prepare () = prepareView view
    let frameView = defaultArg frameView view

    let pointer =
        UiPointer(
            presentation,
            (fun () -> let root, _, _ = prepare () in root),
            bindingsFor,
            interaction,
            updateInteraction,
            updateFocus,
            defaultArg pointerScope (fun () -> "" :> obj),
            onCopyFrameText
        )

    let render () =
        let startedAt = Stopwatch.GetTimestamp()
        beforeFrame ()

        lock gate (fun () ->
            let root, width, height = prepareView frameView
            let state = interaction ()
            let buffer = presentation.NextBuffer(width, height)

            let focusPath = HashSet<Arranged>(HashIdentity.Reference)

            UiLayout.path state.FocusedKey root
            |> Option.iter (List.iter (focusPath.Add >> ignore))

            let cursor =
                UiDraw.draw theme state.View state.FocusedKey focusPath state.Hover theme.Text buffer root

            let pointerScope = pointer.ScopeOf root
            pointer.Highlight(root, buffer)

            frameDrawn buffer

            let frame =
                {
                    Cells = buffer
                    Cursor = cursor
                    CursorColor = theme.CursorColor
                }

            let options =
                modes.Capabilities
                |> Option.map _.Output
                |> Option.defaultValue OutputOptions.Conservative

            let scope = UiFocus.scopeOf root

            compositionSequence <- compositionSequence + 1L

            let layout =
                {
                    CompositionSequence = compositionSequence
                    Root = root
                    PointerRoot =
                        if pointerScope.Modal.IsNone && scope.Element.FocusScope then
                            scope
                        else
                            root
                    Scope = pointerScope
                    Targets = UiLayout.focusables scope ""
                    FocusedKey = state.FocusedKey
                    View = state.View
                }

            bindings.Clear()
            presentation.Prepare(options, frame, layout, startedAt))

    let keyEvent (press: KeyPress) =
        chain ()
        |> List.rev
        |> List.tryPick (fun node -> (bindingsFor node).TryFind press)
        |> function
            | Some action -> action ()
            | None when
                press.Key = Key.Space
                && (press.Modifiers = Modifiers.None || press.Modifiers = Modifiers.Shift)
                ->
                chain ()
                |> List.rev
                |> List.tryPick (fun node ->
                    (bindingsFor node).Text
                    |> Option.bind (fun handler -> if handler " " then Some() else None))
                |> ignore
            | None -> ()

    let textEvent (text: string) =
        let clusters = TextWidth.clusters text |> Seq.toArray
        let withinTextRun = clusters.Length > 1
        let mutable index = 0

        while index < clusters.Length do
            prepare () |> ignore
            let receivers = chain () |> List.rev |> List.map bindingsFor
            let struct (start, length) = clusters[index]
            let part = text.Substring(start, length)

            let press =
                if part = " " then
                    KeyPress.Of Key.Space
                else
                    KeyPress.Of(Key.Character(KeyChord.character part))

            let textOwner = receivers |> List.tryFindIndex (fun target -> target.Text.IsSome)

            let batchOwner =
                textOwner
                |> Option.bind (fun ownerIndex ->
                    let prefix = receivers |> List.take (ownerIndex + 1)
                    let owner = receivers[ownerIndex]

                    if
                        owner.TextBatch.IsSome
                        && (prefix
                            |> List.forall (fun target -> target.TryFind(press, withinTextRun) |> Option.isNone))
                        && (owner.TextBatchBoundary |> Option.exists (fun boundary -> boundary part) |> not)
                    then
                        Some(owner, prefix)
                    else
                        None)

            match batchOwner with
            | Some(owner, prefix) ->
                let mutable last = index + 1
                let mutable endOffset = start + length
                let mutable scanning = true

                while scanning && last < clusters.Length do
                    let struct (nextStart, nextLength) = clusters[last]
                    let nextPart = text.Substring(nextStart, nextLength)

                    let nextPress =
                        if nextPart = " " then
                            KeyPress.Of Key.Space
                        else
                            KeyPress.Of(Key.Character(KeyChord.character nextPart))

                    if
                        (prefix
                         |> List.exists (fun target -> target.TryFind(nextPress, withinTextRun) |> Option.isSome))
                        || (owner.TextBatchBoundary |> Option.exists (fun boundary -> boundary nextPart))
                    then
                        scanning <- false
                    else
                        last <- last + 1
                        endOffset <- nextStart + nextLength

                let batch = text.Substring(start, endOffset - start)
                owner.TextBatch |> Option.iter (fun handler -> handler batch)
                index <- last
            | None ->
                receivers
                |> List.tryPick (fun target ->
                    match target.TryFind(press, withinTextRun), target.Text with
                    | Some action, _ ->
                        action ()
                        Some()
                    | None, Some handler when handler part -> Some()
                    | _ -> None)
                |> ignore

                index <- index + 1

    let pasteEvent (text: string) =
        chain ()
        |> List.rev
        |> List.tryPick (fun node -> (bindingsFor node).Paste)
        |> Option.iter (fun handler -> handler text |> ignore)

    let dispatchInput (event: InputEvent) =
        match event with
        | KeyInput _
        | TextInput _
        | Paste _ ->
            pointer.ClearSelection()
            userActivity ()
        | MouseInput { Action = Press | Drag } -> userActivity ()
        | _ -> ()

        match event with
        | KeyInput press ->
            prepare () |> ignore
            keyEvent press
        | TextInput text -> textEvent text
        | Paste text ->
            prepare () |> ignore
            pasteEvent text
        | MouseInput mouse ->
            pointerView <-
                Some(
                    presentation.Displayed
                    |> Option.map _.View
                    |> Option.defaultValue UiViewState.Empty
                )

            try
                pointer.Dispatch mouse

                if mouse.Action = Drag || mouse.Action = Move then
                    updateInteraction (fun state ->
                        { state with
                            Hover = ValueSome(struct (mouse.Column, mouse.Row))
                        })
            finally
                pointerView <- None
        | Reply(ColorSchemeChanged _) ->
            let active =
                modes.Capabilities
                |> Option.bind _.ColorUpdateMode
                |> Option.exists (fun setting ->
                    setting = ModeSetting.Enabled
                    || setting = ModeSetting.Disabled
                    || setting = ModeSetting.PermanentlyEnabled)

            if active then
                modes.QueryColors <- true
        | Reply(ModeReport(2031, setting) as reply) ->
            modes.Capabilities <-
                modes.Capabilities
                |> Option.map (fun current -> TerminalCapabilities.applyReply current reply)

            if setting = ModeSetting.Disabled && not modes.ManagesColorUpdates then
                modes.ManagesColorUpdates <- true
                modes.EnableColorUpdates <- true
        | Reply((CellPixelSize _ | DeviceAttributes _ | TerminalName _ | KittyGraphicsSupported) as reply) ->
            match modes.Capabilities with
            | Some current ->
                let updated =
                    TerminalCapabilities.applyReply current reply
                    |> TerminalCapabilities.resolveOutput environment

                if updated <> current then
                    modes.Capabilities <- Some updated
                    theme <- themeFor updated
                    presentation.Reset()
            | None -> ()
        | Reply((ColorReport(TerminalColor.Foreground, _, _, _) | ColorReport(TerminalColor.Background, _, _, _)) as reply) ->
            match modes.Capabilities with
            | Some current ->
                let updated = TerminalCapabilities.applyReply current reply

                if updated <> current then
                    modes.Capabilities <- Some updated
                    theme <- themeFor updated
                    presentation.Reset()
            | None -> ()
        | FocusChange focused when focused <> windowFocused ->
            windowFocused <- focused

            if not focused then
                pointer.Reset()

            focusChanged focused
        | FocusChange _
        | Reply _ -> ()

    let dispatch event =
        lock gate (fun () ->
            match event with
            | MouseInput mouse when mouse.Action = Move ->
                if pointer.Active then
                    dispatchInput event
                    true
                else
                    pointer.Move mouse
            | _ ->
                dispatchInput event
                true)

    let loop =
        TerminalRunLoop(
            device,
            environment,
            gate,
            frameInterval,
            modes,
            presentation,
            {
                Starting =
                    fun () ->
                        pointer.ClearSelection()

                        if not windowFocused then
                            windowFocused <- true
                            focusChanged true
                Stopped = pointer.Reset
                ClearSelection = pointer.ClearSelection
                Render = render
                PrepareLayout = fun () -> prepare () |> ignore
                Dispatch = dispatch
                AfterUpdate = fun () -> afterUpdate ()
                FrameCompleted =
                    fun timing ->
                        frameCompleted timing

                        match frameCommitted, presentation.Displayed with
                        | Some observe, Some layout -> observe (timing, layout)
                        | _ -> ()
                CapabilitiesChanged = fun caps -> theme <- themeFor caps
            },
            acquireRun,
            activateRun,
            requestStop,
            releaseRun
        )

    member _.WindowFocused = lock gate (fun () -> windowFocused)

    member internal _.SelectionStyle
        with set callback = pointer.SelectionStyle <- callback

    member _.FocusChanged
        with set (callback: bool -> unit) = focusChanged <- callback

    /// Capture the current terminal occupancy before dispatching clipboard work to a worker.
    member internal _.ClipboardWriter =
        let occupancy = lock lifecycleGate (fun () -> currentRun |> Option.map _.Phase)

        fun text (cancellation: CancellationToken) ->
            match occupancy with
            | Some(UiRunPhase.Running _ as phase) ->
                if cancellation.IsCancellationRequested then
                    Task.FromResult(Error "Terminal copy cancelled.")
                else
                    match TerminalCapabilities.clipboardControl environment text with
                    | Error reason -> Task.FromResult(Error reason)
                    | Ok control ->
                        lock lifecycleGate (fun () ->
                            match currentRun with
                            | Some run when run.Phase = phase -> run.Inbox.WriteClipboardAsync(control, cancellation)
                            | _ -> Task.FromResult(Error "Terminal is not available for copying."))
            | _ -> Task.FromResult(Error "Terminal is not available for copying.")

    member this.NotifyAttention(applicationId: string, message: string, forceBell: bool) =
        lock lifecycleGate (fun () ->
            match currentRun with
            | Some run when run.Phase <> UiRunPhase.Stopping ->
                let protocol =
                    if forceBell then
                        NotificationProtocol.Bell
                    else
                        TerminalCapabilities.notificationProtocol environment this.Capabilities.Name

                run.Inbox.NotifyAttention(TerminalCapabilities.formatNotification applicationId protocol message)
            | _ -> ())

    /// Runs after each input batch, posted action, or resize, outside the state gate.
    member _.AfterUpdate
        with set (callback: unit -> unit) = afterUpdate <- callback

    /// Runs on the UI loop before dispatching active input. Wheel events arrive as presses.
    member _.UserActivity
        with set (callback: unit -> unit) = userActivity <- callback

    member internal _.Theme
        with set value = theme <- value

    /// Runs on the UI loop after drawing the current frame.
    member internal _.FrameDrawn
        with set (callback: CellBuffer -> unit) = frameDrawn <- callback

    /// Runs after successful frame output, outside the state gate.
    member _.FrameCompleted
        with set (callback: UiFrameTiming -> unit) = frameCompleted <- callback

    member internal _.CompositionSequence = lock gate (fun () -> compositionSequence)

    member internal _.FrameCommitted
        with set callback = frameCommitted <- Some callback

    /// Runs on the UI loop immediately before a scheduled frame, outside the state gate.
    member _.BeforeFrame
        with set (callback: unit -> unit) = beforeFrame <- callback

    /// Publish derived layout preparation after bounds are available, before drawing.
    member _.LayoutPrepared
        with set (callback: (string -> Rect option) -> unit) = layoutPrepared <- callback


    /// Request a frame from any thread.
    member _.Invalidate() =
        lock lifecycleGate (fun () ->
            match currentRun with
            | Some run when run.Phase <> UiRunPhase.Stopping -> run.Inbox.Signal UiSignal.Invalidate
            | _ -> ())

    /// Admit work until the run stops; return false when stopped, stopping, or full.
    member _.TryPost(action: unit -> unit) =
        lock lifecycleGate (fun () ->
            match currentRun with
            | Some run when run.Phase <> UiRunPhase.Stopping -> run.Inbox.TryPost action
            | _ -> false)

    /// Await admission from an external producer without blocking the UI loop.
    member _.PostAsync(action: unit -> unit, cancellation: CancellationToken) =
        let mailbox =
            lock lifecycleGate (fun () ->
                match currentRun with
                | Some run when run.Phase <> UiRunPhase.Stopping -> Some run.Inbox
                | _ -> None)

        match mailbox with
        | Some inbox -> inbox.PostAsync(action, cancellation)
        | None -> Task.FromResult false

    /// Run an action on the loop. Reject overflow explicitly; never block the UI thread.
    member this.Post(action: unit -> unit) =
        if not (this.TryPost action) then
            invalidOp "The terminal is not accepting actions, or its action queue is full."

    /// Cancel I/O and end the loop without waiting for input queue capacity.
    member _.Stop() =
        lock lifecycleGate (fun () -> currentRun |> Option.iter requestStop)

    member _.Capabilities =
        modes.Capabilities |> Option.defaultValue TerminalCapabilities.Unknown

    member _.Size = device.Size
    member _.FocusedKey = lock gate (fun () -> (interaction ()).FocusedKey)
    member _.Targets = lock gate (fun () -> targets)

    member _.FocusedTarget =
        lock gate (fun () -> UiFocus.target (interaction ()).FocusedKey targets)

    member _.FocusedRegion =
        lock gate (fun () -> arranged |> Option.bind (UiFocus.region (interaction ()).FocusedKey))

    /// The unmasked editor that has focus, if any.
    member _.FocusedEditor =
        match chain () |> List.tryLast with
        | Some node ->
            match node.Element.Node with
            | Edit(spec, false) when node.Element.Key = (interaction ()).FocusedKey -> Some(spec.Editor, spec.OnChange)
            | _ -> None
        | None -> None

    /// The current item of the focused list, if a list has focus.
    member _.FocusedListItem =
        match chain () |> List.tryLast with
        | Some node when node.Element.Key = (interaction ()).FocusedKey ->
            match node.Element.Node with
            | ListBox spec when not spec.Items.IsEmpty ->
                List.tryItem ((interaction ()).View.ListIndex((interaction ()).FocusedKey, spec)) spec.Items
            | _ -> None
        | _ -> None

    /// Focus an element by key now; missing keys fall back after the next frame.
    member _.Focus(key: string) =
        lock gate (fun () ->
            updateFocus (fun state -> { state with FocusedKey = key })
            focusRequest <- None)

    /// Choose the element to focus from the current targets, or from the
    /// next frame's targets when none is chosen now.
    member _.FocusBy(choose: FocusTarget list -> FocusTarget option) =
        lock gate (fun () ->
            match choose targets with
            | Some target ->
                updateFocus (fun state -> { state with FocusedKey = target.Key })
                focusRequest <- Some choose
            | None -> focusRequest <- Some choose)

    /// Choose a replacement when the focused element disappears, from the
    /// region it was in and the frame's targets.
    member _.Fallback
        with set (value: string -> FocusTarget list -> FocusTarget option) = fallback <- value

    /// The bounds of any element with a key in the last frame.
    member _.Bounds(key: string) =
        lock gate (fun () ->
            presentation.Displayed
            |> Option.bind (fun displayed -> UiLayout.tryFind (fun node -> node.Element.Key = key) displayed.Root)
            |> Option.map _.Bounds)

    member _.FocusNext() = lock gate (fun () -> move 1)

    /// True while the event loop owns the live terminal.
    member _.Running =
        lock lifecycleGate (fun () ->
            match currentRun with
            | Some { Phase = UiRunPhase.Running _ } -> true
            | _ -> false)

    /// Called on the loop. Runs external work after terminal cleanup and returns its result to the loop.
    member internal _.Suspend(work: CancellationToken -> Task<unit -> unit>) =
        lock lifecycleGate (fun () ->
            match currentRun with
            | Some({ Phase = UiRunPhase.Running _ } as run) ->
                pointer.Reset()
                run.Suspension <- Some work
                run.Inbox.CloseClipboard()
                run.Phase <- UiRunPhase.Suspended
                true
            | _ -> false)

    member _.RunAsync(cancellation: CancellationToken) : Task = loop.RunAsync cancellation
