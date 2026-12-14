namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Diagnostics
open System.Threading
open System.Threading.Tasks

[<NoEquality; NoComparison>]
type internal UiFrame =
    {
        Element: Element
        Theme: Theme
        SelectionStyle: Style -> Style
        LayoutPrepared: (string -> Rect option) -> unit
    }

    static member Plain element =
        {
            Element = element
            Theme = Theme.Plain
            SelectionStyle = Style.withAttributes TextAttributes.Reverse
            LayoutPrepared = ignore
        }

[<NoEquality; NoComparison>]
type private PreparedLayout =
    {
        Frame: struct (UiFrame * Arranged * int64) voption
        Targets: FocusTarget list
        Interaction: UiInteractionState
    }

    member this.Root =
        this.Frame
        |> ValueOption.map (fun struct (_, root, _) -> root)
        |> ValueOption.toOption

    member this.Node =
        this.Root
        |> Option.bind (UiLayout.tryFind (fun node -> node.Element.Key = this.Interaction.FocusedKey))

/// Runs an element view on a terminal: draws frames when state changes and
/// dispatches input to the focused element and its ancestors.
///
/// All handlers and the view run on one loop. Other threads use `Post` or
/// `Invalidate`. `RunAsync` restores the terminal on exit. A suspension releases
/// the device while posted actions continue on the loop.
type UiApp
    internal
    (
        device: ITerminalDevice,
        frameView: unit -> UiFrame,
        ?environment: string -> string option,
        ?interaction: unit -> UiInteractionState,
        ?onInteractionChange: UiInteractionState -> unit,
        ?frameInterval: TimeSpan,
        ?noAltScreen: bool,
        ?onCopyFrameText: string -> unit,
        ?pointerScope: unit -> obj,
        ?capabilitiesChanged: TerminalCapabilities -> unit,
        ?focusChanged: bool -> unit,
        ?afterUpdate: unit -> unit,
        ?userActivity: unit -> unit,
        ?frameDrawn: CellBuffer -> unit,
        ?frameCompleted: UiFrameTiming -> unit,
        ?frameCommitted: UiFrameTiming * PresentedLayout -> unit,
        ?beforeFrame: unit -> bool,
        ?fallback: string -> FocusTarget list -> FocusTarget option
    ) =
    static let defaultFrameInterval = TimeSpan.FromMilliseconds 16.

    let validateFrameInterval (interval: TimeSpan) =
        if interval < TimeSpan.Zero || interval > TimeSpan.FromSeconds 1. then
            invalidArg "frameInterval" "Frame interval must be between zero and one second."

    let frameInterval = defaultArg frameInterval defaultFrameInterval

    do validateFrameInterval frameInterval

    let fallback = defaultArg fallback (fun _ _ -> None)

    [<VolatileField>]
    let mutable windowFocused = true

    [<VolatileField>]
    let mutable compositionSequence = 0L

    let mutable localInteraction = UiInteractionState.Empty
    let interaction = defaultArg interaction (fun () -> localInteraction)

    [<VolatileField>]
    let mutable prepared =
        {
            Frame = ValueNone
            Targets = []
            Interaction = UiInteractionState.Empty
        }

    // Only the thread executing a synchronous loop callback can read live interaction.
    let callbackScope = Lock()
    // Invalidation can arrive from another thread while the loop is arranging a frame.
    let mutable layoutVersion = 0L

    let invalidateLayout () =
        Interlocked.Increment(&layoutVersion) |> ignore

    let layoutInteractionChanged (before: UiInteractionState) (after: UiInteractionState) =
        before.FocusedKey <> after.FocusedKey
        || before.FocusedRegion <> after.FocusedRegion
        || not (obj.ReferenceEquals(before.View, after.View))

    let publishInteractionSnapshot state =
        if layoutInteractionChanged prepared.Interaction state then
            invalidateLayout ()

        if not (obj.ReferenceEquals(prepared.Interaction, state)) then
            prepared <- { prepared with Interaction = state }

    let onLoop callback arg =
        Galatea.Sync.withLock callbackScope (fun () ->
            let result = callback arg
            publishInteractionSnapshot (interaction ())
            result)

    let onUpdate callback =
        onLoop (fun arg ->
            callback arg
            invalidateLayout ())

    let currentInteraction () =
        if callbackScope.IsHeldByCurrentThread then
            interaction ()
        else
            prepared.Interaction

    let currentFocus () =
        if callbackScope.IsHeldByCurrentThread then
            { prepared with
                Interaction = interaction ()
            }
        else
            prepared

    let publishInteraction =
        defaultArg onInteractionChange (fun next -> localInteraction <- next)

    let commitInteraction change =
        let current = interaction ()
        let next = change current

        if next <> current then
            publishInteraction next

        next

    let updateInteraction change =
        commitInteraction change |> publishInteractionSnapshot

    let clearScrollOnFocusChange change (state: UiInteractionState) =
        let next: UiInteractionState = change state

        if next.FocusedKey <> state.FocusedKey || next.FocusedRegion <> state.FocusedRegion then
            { next with
                View = next.View.ClearManualScrolls()
            }
        else
            next

    let updateFocus change =
        updateInteraction (clearScrollOnFocusChange change)

    let environment = TerminalCapabilities.environment device environment

    let mutable focusRequest: (FocusTarget list -> FocusTarget option) option = None
    let presentation = TerminalPresentation<PresentedLayout>()

    let bindings =
        Dictionary<Arranged, struct (UiViewState * Bindings)>(HashIdentity.Reference)

    let chain () =
        match prepared.Root with
        | None -> []
        | Some root ->
            match UiLayout.path (interaction ()).FocusedKey root with
            | Some path -> path
            | None -> [ root ]

    let move direction =
        updateFocus (UiFocus.move direction prepared.Targets)

    let focusControl =
        { new IFocusControl with
            member _.FocusNext() = move 1
            member _.FocusPrevious() = move -1

            member _.FocusVertical delta =
                updateFocus (UiFocus.moveVertical delta prepared.Targets)

            member _.FocusHorizontal delta =
                updateFocus (UiFocus.moveHorizontal delta prepared.Targets)

            member _.Focus key =
                updateFocus (fun state -> { state with FocusedKey = key })
        }

    let focusTargets root =
        UiLayout.focusables (UiFocus.scopeOf root) ""

    let resolveFocus root =
        let targets = focusTargets root
        let requested = focusRequest |> Option.bind (fun request -> request targets)
        let resolve = UiFocus.resolve targets requested fallback

        if requested.IsSome then
            commitInteraction (clearScrollOnFocusChange resolve) |> ignore
            focusRequest <- None
        else
            commitInteraction resolve |> ignore

        targets

    let prepareView version width height =
        let bounds =
            {
                X = 0
                Y = 0
                Width = width
                Height = height
            }

        let frame = frameView ()

        let before = interaction ()

        let first =
            UiLayout.arrange before.View before.FocusedKey frame.Element bounds bounds

        let targets = resolveFocus first
        let after = interaction ()

        // Re-arrange when focus moved so a scrolling area and focus-dependent views reflect it.
        let frame, root, targets =
            if
                after.FocusedKey <> before.FocusedKey
                || after.FocusedRegion <> before.FocusedRegion
            then
                let refreshed = frameView ()
                let state = interaction ()

                let root =
                    UiLayout.arrange state.View state.FocusedKey refreshed.Element bounds bounds

                refreshed, root, focusTargets root
            else
                frame, first, targets

        let interaction =
            commitInteraction (fun state ->
                { state with
                    View = UiPrepare.update state.View root
                })

        prepared <-
            {
                Frame = ValueSome(struct (frame, root, version))
                Targets = targets
                Interaction = interaction
            }

        frame.LayoutPrepared(fun key ->
            UiLayout.tryFind (fun node -> node.Element.Key = key) root
            |> Option.map _.Bounds)

        bindings.Clear()
        frame, root

    let prepare () =
        let struct (width, height) = device.Size
        let width, height = max 1 width, max 1 height
        publishInteractionSnapshot (interaction ())
        let version = Volatile.Read(&layoutVersion)

        match prepared.Frame with
        | ValueSome(struct (frame, root, current)) when
            current = version && root.Bounds.Width = width && root.Bounds.Height = height
            ->
            frame, root
        | _ -> prepareView version width height

    let prepareRoot () = snd (prepare ())

    let bindingsFor view (node: Arranged) =
        match bindings.TryGetValue node with
        | true, struct (inputView, existing) when obj.ReferenceEquals(view, inputView) -> existing
        | _ ->
            let created = Bindings(focusControl, node.Bounds)

            UiDefaults.bind prepareRoot invalidateLayout interaction view updateInteraction node created

            for configure in node.Element.Configure do
                configure created

            bindings[node] <- struct (view, created)
            created

    let keyBindings node = bindingsFor (interaction ()).View node

    let pointer =
        UiPointer(
            presentation,
            prepareRoot,
            bindingsFor,
            interaction,
            updateInteraction,
            updateFocus,
            defaultArg pointerScope (fun () -> "" :> obj),
            onCopyFrameText
        )

    let render () =
        let startedAt = Stopwatch.GetTimestamp()

        if beforeFrame |> Option.exists (fun update -> update ()) then
            invalidateLayout ()

        let description, root = prepare ()
        let theme = description.Theme
        let state = interaction ()
        let buffer = presentation.NextBuffer(root.Bounds.Width, root.Bounds.Height)

        let focusPath = HashSet<Arranged>(HashIdentity.Reference)

        UiLayout.path state.FocusedKey root
        |> Option.iter (List.iter (focusPath.Add >> ignore))

        let cursor =
            UiDraw.draw theme state.View state.FocusedKey focusPath state.Hover theme.Text buffer root

        let pointerScope = pointer.ScopeOf root
        pointer.Highlight(root, buffer, description.SelectionStyle)

        frameDrawn |> Option.iter (fun observe -> observe buffer)

        let frame =
            {
                Cells = buffer
                Cursor = cursor
                CursorColor = theme.CursorColor
            }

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
                Targets = prepared.Targets
                FocusedKey = state.FocusedKey
                View = state.View
            }

        frame, layout, startedAt

    let keyEvent (press: KeyPress) =
        chain ()
        |> List.rev
        |> List.tryPick (fun node -> (keyBindings node).TryFind press)
        |> function
            | Some action -> action ()
            | None when
                press.Key = Key.Space
                && (press.Modifiers = Modifiers.None || press.Modifiers = Modifiers.Shift)
                ->
                chain ()
                |> List.rev
                |> List.tryPick (fun node ->
                    (keyBindings node).Text
                    |> Option.bind (fun handler -> if handler " " then Some() else None))
                |> ignore
            | None -> ()

    let textEvent (text: string) =
        let clusters = TextWidth.clusters text |> Seq.toArray
        let withinTextRun = clusters.Length > 1
        let mutable index = 0

        while index < clusters.Length do
            prepare () |> ignore
            let receivers = chain () |> List.rev |> List.map keyBindings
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

            invalidateLayout ()

    let pasteEvent (text: string) =
        chain ()
        |> List.rev
        |> List.tryPick (fun node -> (keyBindings node).Paste)
        |> Option.iter (fun handler -> handler text |> ignore)

    let dispatchInput (event: InputEvent) =
        match event with
        | KeyInput _
        | TextInput _
        | Paste _ ->
            pointer.ClearSelection()
            userActivity |> Option.iter (fun notify -> notify ())
        | MouseInput { Action = Press | Drag } -> userActivity |> Option.iter (fun notify -> notify ())
        | _ -> ()

        match event with
        | KeyInput press ->
            prepare () |> ignore
            keyEvent press
            invalidateLayout ()
        | TextInput text -> textEvent text
        | Paste text ->
            prepare () |> ignore
            pasteEvent text
            invalidateLayout ()
        | MouseInput mouse ->
            pointer.Dispatch mouse

            if mouse.Action = Drag || mouse.Action = Move then
                updateInteraction (fun state ->
                    { state with
                        Hover = ValueSome(struct (mouse.Column, mouse.Row))
                    })

            invalidateLayout ()
        | FocusChange focused when focused <> windowFocused ->
            windowFocused <- focused

            if not focused then
                pointer.Reset()

            focusChanged |> Option.iter (fun notify -> notify focused)
            invalidateLayout ()
        | FocusChange _
        | Reply _ -> ()

    let dispatch event =
        match event with
        | MouseInput mouse when mouse.Action = Move ->
            if pointer.Active then
                dispatchInput event
                true
            else
                let changed = pointer.Move mouse

                if changed then
                    invalidateLayout ()

                changed
        | _ ->
            dispatchInput event
            true

    let loop =
        TerminalRunLoop(
            device,
            environment,
            frameInterval,
            defaultArg noAltScreen false,
            presentation,
            {
                Starting =
                    onUpdate (fun () ->
                        pointer.ClearSelection()

                        if not windowFocused then
                            windowFocused <- true
                            focusChanged |> Option.iter (fun notify -> notify true))
                Stopped = onLoop pointer.Reset
                ClearSelection = pointer.ClearSelection
                Render = onLoop render
                PrepareLayout = onLoop (prepare >> ignore)
                Dispatch = onLoop dispatch
                AfterUpdate = afterUpdate |> Option.map onLoop |> Option.defaultValue ignore
                FrameCompleted =
                    onLoop (fun timing ->
                        frameCompleted |> Option.iter (fun observe -> observe timing)

                        match frameCommitted, presentation.Displayed with
                        | Some observe, Some layout ->
                            observe (timing, layout)
                            // The committed frame can change bindings on an already prepared view.
                            invalidateLayout ()
                        | _ -> ())
                CapabilitiesChanged = onUpdate (defaultArg capabilitiesChanged ignore)
            }
        )

    member _.WindowFocused = windowFocused
    member internal _.ClipboardWriter = loop.ClipboardWriter

    member _.NotifyAttention(applicationId, message, forceBell) =
        loop.NotifyAttention(applicationId, message, forceBell)

    member internal _.CompositionSequence = compositionSequence

    member _.Invalidate() =
        invalidateLayout ()
        loop.Invalidate()

    member _.TryPost(action) = loop.TryPost(onUpdate action)

    member _.PostAsync(action, cancellation) =
        loop.PostAsync(onUpdate action, cancellation)

    member this.Post(action) =
        if not (this.TryPost action) then
            invalidOp "The terminal is not accepting actions, or its action queue is full."

    member _.Stop() = loop.Stop()
    member _.Capabilities = loop.Capabilities
    member _.Size = device.Size
    member _.FocusedKey = (currentInteraction ()).FocusedKey
    member _.Targets = prepared.Targets

    member _.FocusedTarget =
        let focus = currentFocus ()
        UiFocus.target focus.Interaction.FocusedKey focus.Targets

    member _.FocusedRegion =
        let focus = currentFocus ()
        focus.Root |> Option.bind (UiFocus.region focus.Interaction.FocusedKey)

    member _.FocusedEditor =
        (currentFocus ()).Node
        |> Option.bind (fun node ->
            match node.Element.Node with
            | Edit(spec, false) -> Some(spec.Editor, spec.OnChange)
            | _ -> None)

    member _.FocusedListItem =
        let focus = currentFocus ()

        focus.Node
        |> Option.bind (fun node ->
            match node.Element.Node with
            | ListBox spec -> spec.TryItem(focus.Interaction.View.ListIndex(focus.Interaction.FocusedKey, spec))
            | _ -> None)

    /// On the loop or before startup, focus an element by key now; missing keys fall back after the next frame.
    member _.Focus(key: string) =
        updateFocus (fun state -> { state with FocusedKey = key })
        focusRequest <- None

    /// Choose the element to focus from the current targets, or from the
    /// next frame's targets when none is chosen now.
    member _.FocusBy(choose: FocusTarget list -> FocusTarget option) =
        match choose prepared.Targets with
        | Some target ->
            updateFocus (fun state -> { state with FocusedKey = target.Key })
            focusRequest <- Some choose
        | None -> focusRequest <- Some choose

        invalidateLayout ()

    /// The bounds of any element with a key in the last frame.
    member _.Bounds(key: string) =
        presentation.Displayed
        |> Option.bind (fun layout -> UiLayout.tryFind (fun node -> node.Element.Key = key) layout.Root)
        |> Option.map _.Bounds

    member _.FocusNext() = move 1

    member _.Running = loop.Running

    member internal _.Suspend(work: CancellationToken -> Task<unit -> unit>) =
        loop.Suspend(fun token ->
            task {
                let! resume = work token
                return onUpdate resume
            })

    member _.RunAsync(cancellation: CancellationToken) : Task = loop.RunAsync cancellation
