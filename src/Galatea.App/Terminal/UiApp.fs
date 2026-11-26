namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Diagnostics
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks

type private PresentedLayout =
    { Root: Arranged
      PointerRoot: Arranged
      Targets: FocusTarget list
      View: UiViewState }

[<RequireQualifiedAccess>]
type private UiRunPhase =
    | Starting
    | Running of occupancy: obj
    | Suspended
    | Stopping

type private UiRun =
    { Inbox: UiMailbox
      Cancellation: CancellationTokenSource
      mutable Phase: UiRunPhase
      mutable Suspension: (CancellationToken -> Task<unit -> unit>) option
      mutable CancellationCompletion: Task }

type private PointerCapture =
    { Button: MouseButton
      Drag: DragSession
      DragOwner: Arranged
      Click: (MouseArgs * (MouseArgs -> unit) * Arranged) option }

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
        ?environment: string -> string option,
        ?gate: obj,
        ?interaction: unit -> UiInteractionState,
        ?onInteractionChange: UiInteractionState -> unit,
        ?frameInterval: TimeSpan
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
    let mutable lastAttention = None
    let attentionInterval = TimeSpan.FromSeconds 2.

    let attentionDelay () =
        match lastAttention with
        | Some sent -> max TimeSpan.Zero (attentionInterval - Stopwatch.GetElapsedTime(sent))
        | None -> TimeSpan.Zero

    let mutable afterUpdate: unit -> unit = ignore
    let mutable userActivity: unit -> unit = ignore
    let mutable frameDrawn: CellBuffer -> unit = ignore
    let mutable frameCompleted: UiFrameTiming -> unit = ignore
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

    let updateFocus change =
        updateInteraction (fun state ->
            let next = change state

            if next.FocusedKey <> state.FocusedKey || next.FocusedRegion <> state.FocusedRegion then
                { next with
                    View = next.View.ClearManualScrolls() }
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
                { Inbox = new UiMailbox()
                  Cancellation = new CancellationTokenSource()
                  Phase = UiRunPhase.Starting
                  Suspension = None
                  CancellationCompletion = Task.CompletedTask }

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

    let mutable theme = Theme.Plain
    let mutable capabilities: TerminalCapabilities option = None
    let mutable focusRequest: (FocusTarget list -> FocusTarget option) option = None
    let mutable arranged: Arranged option = None
    // Pointer coordinates describe the frame the user could see, even when
    // earlier queued input has prepared a newer, unpainted keyboard view.
    let presentation = TerminalPresentation<PresentedLayout>()
    let mutable pointerView: UiViewState option = None

    let inputView () =
        pointerView |> Option.defaultWith (fun () -> (interaction ()).View)

    let mutable targets: FocusTarget list = []
    let mutable queryColors = false
    let mutable queryCellPixels = false
    let mutable enableColorUpdates = false
    let mutable pointerCapture: PointerCapture option = None
    let mutable lastPress = struct (0L, -1, -1, 0)
    let mutable pushedKeyboard = false
    let mutable managesColorUpdates = false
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
                updateFocus (fun state -> { state with FocusedKey = key }) }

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

    let prepare () =
        lock gate (fun () ->
            let struct (width, height) = device.Size
            let width, height = max 1 width, max 1 height

            let bounds =
                { X = 0
                  Y = 0
                  Width = width
                  Height = height }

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
                    View = UiPrepare.update state.View root })

            arranged <- Some root

            layoutPrepared (fun key ->
                UiLayout.tryFind (fun node -> node.Element.Key = key) root
                |> Option.map _.Bounds)

            bindings.Clear()
            root, width, height)

    let rec prepareCanvases (node: Arranged) =
        let element = node.Element

        let prepared =
            match element.Node, element.PrepareCanvas with
            | Canvas canvas, Some prepare ->
                let draw, configure = prepare node.Bounds

                { element with
                    Node = Canvas { canvas with Draw = draw }
                    Configure = configure :: element.Configure
                    PrepareCanvas = None }
            | _ -> element

        if node.Children.IsEmpty && obj.ReferenceEquals(element, prepared) then
            node
        else
            { node with
                Element = prepared
                Children = List.map prepareCanvases node.Children }

    let render () =
        let startedAt = Stopwatch.GetTimestamp()
        beforeFrame ()

        lock gate (fun () ->
            let root, width, height = prepare ()
            let root = prepareCanvases root
            let state = interaction ()
            let buffer = presentation.NextBuffer(width, height)

            let focusPath = HashSet<Arranged>(HashIdentity.Reference)

            UiLayout.path state.FocusedKey root
            |> Option.iter (List.iter (focusPath.Add >> ignore))

            let cursor =
                UiDraw.draw theme state.View state.FocusedKey focusPath state.Hover theme.Text buffer root

            frameDrawn buffer
            let frame = { Cells = buffer; Cursor = cursor }

            let options =
                capabilities
                |> Option.map _.Output
                |> Option.defaultValue OutputOptions.Conservative

            let scope = UiFocus.scopeOf root

            let layout =
                { Root = root
                  PointerRoot = if scope.Element.FocusScope then scope else root
                  Targets = UiLayout.focusables scope ""
                  View = state.View }

            bindings.Clear()
            presentation.Prepare(options, frame, layout, startedAt))

    let mouseArgs (event: MouseEvent) (node: Arranged) clicks =
        { Column = event.Column
          Row = event.Row
          LocalColumn = event.Column - node.Bounds.X
          LocalRow = event.Row - node.Bounds.Y
          Bounds = node.Bounds
          Button = event.Button
          Modifiers = event.Modifiers
          ClickCount = clicks }

    let activeOwner (root: Arranged) (owner: Arranged) =
        if owner.Element.Key = "" then
            UiLayout.tryFind (fun current -> obj.ReferenceEquals(current.Element, owner.Element)) (UiFocus.scopeOf root)
        else
            UiLayout.path owner.Element.Key (UiFocus.scopeOf root)
            |> Option.bind List.tryLast
            |> Option.filter (fun current ->
                match owner.Element.Node, current.Element.Node with
                | Button _, Button _
                | ListBox _, ListBox _
                | Edit _, Edit _
                | Canvas _, Canvas _ -> true
                | _ -> false)

    let keyEvent (press: KeyPress) =
        chain ()
        |> List.rev
        |> List.tryPick (fun node -> (bindingsFor node).TryFind press)
        |> Option.iter (fun action -> action ())

    let textEvent (text: string) =
        let clusters = TextWidth.clusters text |> Seq.toArray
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
                        && (prefix |> List.forall (fun target -> target.TryFind press |> Option.isNone))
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
                        (prefix |> List.exists (fun target -> target.TryFind nextPress |> Option.isSome))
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
                    match target.TryFind press, target.Text with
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

    let mouseEvent (event: MouseEvent) =
        match presentation.Displayed with
        | None -> ()
        | Some displayed ->
            let root = displayed.PointerRoot

            match event.Action, event.Button with
            | Drag, _ ->
                updateInteraction (fun state ->
                    { state with
                        Hover = ValueSome(struct (event.Column, event.Row)) })

                match pointerCapture with
                | Some capture when event.Button = capture.Button || event.Button = NoButton ->
                    let current, _, _ = prepare ()

                    match activeOwner current capture.DragOwner with
                    | Some currentOwner ->
                        pointerCapture <-
                            Some
                                { capture with
                                    DragOwner = currentOwner
                                    Click = None }

                        capture.Drag.Move(mouseArgs event currentOwner 1)
                    | None -> pointerCapture <- None
                | _ -> ()
            | Release, button when
                pointerCapture
                |> Option.exists (fun capture -> button = capture.Button || button = NoButton)
                ->
                let current, _, _ = prepare ()
                let capture = pointerCapture
                pointerCapture <- None

                capture
                |> Option.iter (fun capture ->
                    activeOwner current capture.DragOwner
                    |> Option.iter (fun currentOwner -> capture.Drag.Finish(mouseArgs event currentOwner 1))

                    capture.Click
                    |> Option.iter (fun (args, handler, owner) ->
                        activeOwner current owner |> Option.iter (fun _ -> handler args)))
            | Release, _
            | Move, _ -> ()
            | Press, button ->
                if button = Left || button = Right || button = Middle then
                    pointerCapture <- None

                let path =
                    UiLayout.pathAt event.Column event.Row root
                    |> Option.defaultValue (if root.Element.FocusScope then [] else [ root ])

                let deepest = path |> List.rev

                let onListDivider () =
                    deepest
                    |> List.tryHead
                    |> Option.exists (fun node ->
                        match node.Element.Node with
                        | ListBox spec ->
                            displayed.View.ListIndexAt(node.Element.Key, spec, event.Row - node.Bounds.Y)
                            |> spec.Dividers.Contains
                        | _ -> false)

                // Pointer input outside a modal layer's content dismisses it.
                let outside =
                    match UiFocus.modalLayer root with
                    | Some(layer, content) when path |> List.exists (fun node -> obj.ReferenceEquals(node, content)) ->
                        let last = List.last path

                        match last.Element.Node with
                        | Empty
                        | Stack _
                        | Flow _
                        | Layers _
                        | Padded _
                        | Scroll _
                        | Placed _ -> layer.OnOutsideClick
                        | _ -> None
                    | _ -> None

                match outside, button with
                | Some dismiss, (Left | Right | Middle) -> dismiss ()
                | _, (WheelUp | WheelDown) ->
                    let delta = if button = WheelUp then -3 else 3

                    deepest
                    |> List.tryPick (fun node -> (bindingsFor node).Wheel |> Option.map (fun handler -> handler, node))
                    |> Option.iter (fun (handler, node) -> handler delta (mouseArgs event node 1))
                | _, Left when onListDivider () -> ()
                | _, Left ->
                    let struct (time, x, y, count) = lastPress
                    let now = Stopwatch.GetTimestamp()

                    let clicks =
                        if
                            x = event.Column
                            && y = event.Row
                            && Stopwatch.GetElapsedTime(time, now).TotalMilliseconds < 450.
                        then
                            count + 1
                        else
                            1

                    lastPress <- struct (now, event.Column, event.Row, clicks)

                    // Clicking focuses the nearest focusable element, if it is in scope.
                    deepest
                    |> List.tryFind (fun node -> UiLayout.isFocusable node.Element)
                    |> Option.filter (fun node ->
                        (presentation.Displayed |> Option.map _.Targets |> Option.defaultValue [])
                        |> List.exists (fun target -> target.Key = node.Element.Key))
                    |> Option.iter (fun node ->
                        updateFocus (fun state ->
                            { state with
                                FocusedKey = node.Element.Key }))

                    let double =
                        if clicks >= 2 then
                            deepest
                            |> List.tryPick (fun node ->
                                (bindingsFor node).DoubleClick |> Option.map (fun handler -> handler, node))
                        else
                            None

                    match double with
                    | Some(handler, node) -> handler (mouseArgs event node clicks)
                    | None ->
                        let drag =
                            deepest
                            |> List.tryPick (fun node ->
                                (bindingsFor node).Drag
                                |> Option.bind (fun start -> start (mouseArgs event node clicks))
                                |> Option.map (fun session -> session, node))

                        let click =
                            deepest
                            |> List.tryPick (fun node ->
                                (bindingsFor node).Click |> Option.map (fun handler -> handler, node))

                        match drag, click with
                        | Some(session, owner), Some(handler, node) ->
                            pointerCapture <-
                                Some
                                    { Button = Left
                                      Drag = session
                                      DragOwner = owner
                                      Click = Some(mouseArgs event node clicks, handler, node) }
                        | Some(session, owner), None ->
                            pointerCapture <-
                                Some
                                    { Button = Left
                                      Drag = session
                                      DragOwner = owner
                                      Click = None }
                        | None, Some(handler, node) -> handler (mouseArgs event node clicks)
                        | None, None -> ()
                | _, Right ->
                    let drag =
                        deepest
                        |> List.tryPick (fun node ->
                            (bindingsFor node).RightDrag
                            |> Option.bind (fun start -> start (mouseArgs event node 1))
                            |> Option.map (fun session -> session, node))

                    let click =
                        deepest
                        |> List.tryPick (fun node ->
                            (bindingsFor node).RightClick |> Option.map (fun handler -> handler, node))

                    match drag with
                    | Some(session, owner) ->
                        pointerCapture <-
                            Some
                                { Button = Right
                                  Drag = session
                                  DragOwner = owner
                                  Click =
                                    click
                                    |> Option.map (fun (handler, node) -> mouseArgs event node 1, handler, node) }
                    | None -> click |> Option.iter (fun (handler, node) -> handler (mouseArgs event node 1))
                | _ -> ()

    let movePointer (mouse: MouseEvent) =
        let layout = presentation.Displayed
        let previous = (interaction ()).Hover
        let hover = ValueSome(struct (mouse.Column, mouse.Row))

        updateInteraction (fun state -> { state with Hover = hover })

        let hitsHoverTarget position =
            layout
            |> Option.exists (fun displayed ->
                position
                |> ValueOption.exists (fun struct (column, row) ->
                    UiLayout.hitsHoverTarget column row displayed.PointerRoot))

        previous <> hover && (hitsHoverTarget previous || hitsHoverTarget hover)

    let dispatchInput (event: InputEvent) =
        match event with
        | KeyInput _
        | TextInput _
        | Paste _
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
                mouseEvent mouse
            finally
                pointerView <- None
        | Reply(ColorSchemeChanged _) ->
            let active =
                capabilities
                |> Option.bind _.ColorUpdateMode
                |> Option.exists (fun setting -> setting = 1 || setting = 2 || setting = 3)

            if active then
                queryColors <- true
        | Reply(ModeReport(2031, setting) as reply) ->
            capabilities <-
                capabilities
                |> Option.map (fun current -> TerminalCapabilities.applyReply current reply)

            if setting = 2 && not managesColorUpdates then
                managesColorUpdates <- true
                enableColorUpdates <- true
        | Reply((CellPixelSize _ | DeviceAttributes _ | TerminalName _ | KittyGraphicsSupported) as reply) ->
            match capabilities with
            | Some current ->
                let updated =
                    TerminalCapabilities.applyReply current reply
                    |> TerminalCapabilities.resolveOutput environment

                if updated <> current then
                    capabilities <- Some updated
                    theme <- themeFor updated
                    presentation.Reset()
            | None -> ()
        | Reply((ColorReport(-1, _, _, _) | ColorReport(-2, _, _, _)) as reply) ->
            match capabilities with
            | Some current ->
                let updated = TerminalCapabilities.applyReply current reply

                if updated <> current then
                    capabilities <- Some updated
                    theme <- themeFor updated
                    presentation.Reset()
            | None -> ()
        | FocusChange focused when focused <> windowFocused ->
            windowFocused <- focused
            focusChanged focused
        | FocusChange _
        | Reply _ -> ()

    let dispatch event =
        lock gate (fun () ->
            match event with
            | MouseInput mouse when mouse.Action = Move -> movePointer mouse
            | _ ->
                dispatchInput event
                true)

    member _.WindowFocused = windowFocused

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

    member this.NotifyAttention(message: string, forceBell: bool) =
        lock lifecycleGate (fun () ->
            match currentRun with
            | Some run when run.Phase <> UiRunPhase.Stopping ->
                let protocol =
                    if forceBell then
                        NotificationProtocol.Bell
                    else
                        TerminalCapabilities.notificationProtocol environment this.Capabilities.Name

                run.Inbox.NotifyAttention(TerminalCapabilities.formatNotification protocol message)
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
        capabilities |> Option.defaultValue TerminalCapabilities.Unknown

    member _.Size = device.Size
    member _.FocusedKey = (interaction ()).FocusedKey
    member _.Targets = targets

    member _.FocusedTarget = UiFocus.target (interaction ()).FocusedKey targets

    member _.FocusedRegion =
        arranged |> Option.bind (UiFocus.region (interaction ()).FocusedKey)

    /// The editor that has focus, if any.
    member _.FocusedEditor =
        match chain () |> List.tryLast with
        | Some node ->
            match node.Element.Node with
            | Edit spec when node.Element.Key = (interaction ()).FocusedKey -> Some(spec.Editor, spec.OnChange)
            | _ -> None
        | None -> None

    /// The current item of the focused list, if a list has focus.
    member _.FocusedListItem =
        match chain () |> List.tryLast with
        | Some node when node.Element.Key = (interaction ()).FocusedKey ->
            match node.Element.Node with
            | ListBox spec when not spec.Items.IsEmpty ->
                Some spec.Items[(interaction ()).View.ListIndex((interaction ()).FocusedKey, spec)]
            | _ -> None
        | _ -> None

    /// Focus an element by key now; missing keys fall back after the next frame.
    member _.Focus(key: string) =
        updateFocus (fun state -> { state with FocusedKey = key })
        focusRequest <- None

    /// Choose the element to focus from the current targets, or from the
    /// next frame's targets when none is chosen now.
    member _.FocusBy(choose: FocusTarget list -> FocusTarget option) =
        match choose targets with
        | Some target ->
            updateFocus (fun state -> { state with FocusedKey = target.Key })
            focusRequest <- Some choose
        | None -> focusRequest <- Some choose

    /// Choose a replacement when the focused element disappears, from the
    /// region it was in and the frame's targets.
    member _.Fallback
        with set (value: string -> FocusTarget list -> FocusTarget option) = fallback <- value

    /// The bounds of any element with a key in the last frame.
    member _.Bounds(key: string) =
        presentation.Displayed
        |> Option.bind (fun displayed -> UiLayout.tryFind (fun node -> node.Element.Key = key) displayed.Root)
        |> Option.map _.Bounds

    member _.FocusNext() = move 1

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
                run.Suspension <- Some work
                run.Inbox.CloseClipboard()
                run.Phase <- UiRunPhase.Suspended
            | _ -> ())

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
                            afterUpdate ()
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
            lock gate (fun () ->
                lastAttention <- None

                if not windowFocused then
                    windowFocused <- true
                    focusChanged true)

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
            let originalModes = Dictionary<int, int>()
            managesColorUpdates <- false
            queryColors <- false
            queryCellPixels <- false
            enableColorUpdates <- false
            use writer = new TerminalWriter(device.Write)
            let write text = writer.WriteAsync(text, stop.Token)
            let outputReady () = inbox.Signal UiSignal.OutputReady

            let draw () =
                let frame = render ()

                lock gate (fun () -> presentation.SubmitFrame(writer, frame, stop.Token, outputReady))
                |> Option.iter frameCompleted

                frame.Text <> ""

            let mutable failure: ExceptionDispatchInfo option = None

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
                                            Task.WhenAny(read, Task.Delay(30, stop.Token))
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
                    capabilities <- Some current
                    theme <- themeFor current

                    if not finishRequested && current.ColorUpdateMode = Some 2 then
                        managesColorUpdates <- true
                        let! _ = write TerminalCapabilities.enableColorUpdates
                        ()

                    if
                        not finishRequested
                        && current.KeyboardFlags.IsSome
                        && TerminalCapabilities.keyboardAllowed environment
                    then
                        let! _ = write TerminalCapabilities.pushKeyboard
                        ()
                        pushedKeyboard <- true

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
                                    afterUpdate ()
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
                                afterUpdate ()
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
                            presentation.Reset()

                            if capabilities |> Option.exists _.CellPixels.IsSome then
                                queryCellPixels <- true

                            dirty <- true
                            afterUpdate ()

                        if signals &&& UiSignal.Invalidate <> UiSignal.None then
                            dirty <- true

                        lock gate presentation.Poll |> Option.iter frameCompleted

                        if writingAttention && presentation.IsIdle then
                            writingAttention <- false
                            lastAttention <- Some(Stopwatch.GetTimestamp())

                        let elapsed = elapsedSinceFrame ()

                        if presentation.IsIdle && (queryColors || queryCellPixels || enableColorUpdates) then
                            let control =
                                TerminalCapabilities.refreshQueries queryColors queryCellPixels enableColorUpdates

                            queryColors <- false
                            queryCellPixels <- false
                            enableColorUpdates <- false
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
                                if dispatch (nextInput ()) then
                                    inputChanged <- true

                                handled <- handled + 1

                            if inputChanged then
                                dirty <- true

                                // Reconcile the input owner's selection before a posted update can change it again.
                                if run.Suspension.IsNone && not run.Cancellation.IsCancellationRequested then
                                    prepare () |> ignore

                            afterUpdate ()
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
                                        [ if dirty then
                                              TimeSpan.FromMilliseconds(
                                                  max 0. (frameInterval.TotalMilliseconds - elapsedSinceFrame ())
                                              )
                                          if inbox.HasAttention then
                                              attentionDelay () ]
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
                    readerError |> Option.iter raise
                with
                | :? OperationCanceledException when run.Cancellation.IsCancellationRequested -> ()
                // boundary: UI event loop captures primary failure so reader stop and terminal restore run first.
                | error -> failure <- Some(ExceptionDispatchInfo.Capture error)

                do! stopTerminal ()

                // Input must stop before a handoff or a later run can reuse the device.
                try
                    do! reader
                // boundary: The reader failure surfaces through captured failure; shutdown only joins the reader.
                with _ ->
                    ()

                failure |> Option.iter (fun error -> error.Throw())
            finally
                dispatching |> Option.iter (fun delivery -> (delivery :> IDisposable).Dispose())
                presentation.JoinPending()

                try
                    use cleanup = new CancellationTokenSource(TimeSpan.FromMilliseconds 250.)

                    if entered then
                        let restore =
                            TerminalCapabilities.leaveModes originalModes managesColorUpdates pushedKeyboard

                        try
                            writer.WriteAsync(restore, cleanup.Token).GetAwaiter().GetResult() |> ignore
                        // boundary: Best-effort terminal mode restore; the device may already be gone.
                        with _ ->
                            ()

                    managesColorUpdates <- false
                    pushedKeyboard <- false
                finally
                    try
                        if startAttempted then
                            device.Stop()
                    finally
                        pointerCapture <- None
        }

    member this.RunAsync(cancellation: CancellationToken) : Task =
        task {
            let run = acquireRun cancellation

            use _run =
                { new IAsyncDisposable with
                    member _.DisposeAsync() = ValueTask(releaseRun run) }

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
