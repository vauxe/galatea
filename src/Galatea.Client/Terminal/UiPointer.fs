namespace Galatea.Terminal

open System
open System.Diagnostics

[<NoComparison>]
type internal PointerScope =
    {
        Surface: obj
        FocusScope: string
        Modal: string option
    }

[<NoEquality; NoComparison>]
type internal PresentedLayout =
    {
        CompositionSequence: int64
        Root: Arranged
        PointerRoot: Arranged
        Scope: PointerScope
        Targets: FocusTarget list
        FocusedKey: string
        View: UiViewState
    }

[<NoEquality; NoComparison>]
type private ClickTarget =
    {
        Owner: Arranged
        Row: (int * string option * string) option
        Hit: PointerHit option
        Handler: MouseArgs -> unit
    }

[<NoEquality; NoComparison>]
type private ClickIdentity =
    | Control of ClickTarget
    | Word of anchor: struct (int * int) * endpoint: struct (int * int) * text: string

[<NoComparison>]
type private FrameRange =
    {
        Snapshot: CellSelection.Snapshot
        Anchor: struct (int * int)
        Endpoint: struct (int * int)
        Scope: PointerScope
    }

[<NoEquality; NoComparison>]
type private PointerPress =
    {
        Event: MouseEvent
        Path: Arranged list
        Scope: PointerScope
        Click: ClickTarget option
        DoubleClick: ClickTarget option
        Outside: (unit -> unit) option
    }

[<NoEquality; NoComparison>]
type private PointerGesture =
    | Pending of PointerPress * CellSelection.Snapshot option
    | OwnedDrag of PointerPress * DragSession * Arranged * moved: bool
    | FrameDrag of FrameRange
    | FrameSelected of FrameRange

type internal UiPointer
    (
        presentation: TerminalPresentation<PresentedLayout>,
        prepare: unit -> Arranged,
        bind: UiViewState -> Arranged -> Bindings,
        interaction: unit -> UiInteractionState,
        updateInteraction: (UiInteractionState -> UiInteractionState) -> unit,
        updateFocus: (UiInteractionState -> UiInteractionState) -> unit,
        pointerScope: unit -> obj,
        onCopyFrameText: (string -> unit) option
    ) =
    let mutable pointer: PointerGesture option = None

    let mutable lastClick: (int64 * struct (int * int) * PointerScope * ClickIdentity * int) option =
        None


    let clearFrameSelection () =
        match pointer with
        | Some(Pending _ | FrameDrag _ | FrameSelected _) -> pointer <- None
        | _ -> ()

        lastClick <- None

    let scopeOf root =
        {
            Surface = pointerScope ()
            FocusScope = (UiFocus.scopeOf root).Element.Key
            Modal = UiFocus.modalLayer root |> Option.map (fun (_, node) -> node.Element.Key)
        }

    let cancelChangedScope scope =
        let oldScope =
            match pointer with
            | Some(Pending(press, _)) -> Some press.Scope
            | Some(FrameDrag range | FrameSelected range) -> Some range.Scope
            | _ -> None

        if oldScope |> Option.exists ((<>) scope) then
            clearFrameSelection ()

    let mouseArgs (event: MouseEvent) (node: Arranged) clicks =
        {
            Column = event.Column
            Row = event.Row
            LocalColumn = event.Column - node.Bounds.X
            LocalRow = event.Row - node.Bounds.Y
            Bounds = node.Bounds
            Button = event.Button
            Modifiers = event.Modifiers
            ClickCount = clicks
        }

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
                | Canvas _, Canvas _ -> true
                | Edit(_, before), Edit(_, after) -> before = after
                | _ -> false)

    let position (event: MouseEvent) = struct (event.Column, event.Row)

    let hitPath (event: MouseEvent) (displayed: PresentedLayout) =
        let root = displayed.PointerRoot

        UiLayout.pathAt event.Column event.Row root
        |> Option.defaultValue (if root.Element.FocusScope then [] else [ root ])
        |> List.rev

    let outsideClick (root: Arranged) path =
        match UiFocus.modalLayer root, path with
        | Some(layer, content), last :: _ when path |> List.exists (fun node -> obj.ReferenceEquals(node, content)) ->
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

    let rowIdentity (node: Arranged) (spec: ListSpec) index =
        if spec.IsSelectable index then
            let key = List.tryItem index node.Element.PointerRowKeys |> Option.flatten
            Some(index, key, spec.Items[index])
        else
            None

    let pointerHit (event: MouseEvent) (node: Arranged) =
        node.Element.PointerHit
        |> Option.map (fun hit -> hit node.Bounds (event.Column - node.Bounds.X) (event.Row - node.Bounds.Y))

    let clickTarget bindingsFor (event: MouseEvent) (view: UiViewState) binding (path: Arranged list) =
        path
        |> List.tryPick (fun node ->
            let target row =
                binding (bindingsFor node)
                |> Option.map (fun handler ->
                    {
                        Owner = node
                        Row = row
                        Hit = pointerHit event node
                        Handler = handler
                    })

            match node.Element.Node with
            | ListBox spec ->
                view.ListIndexAt(node.Element.Key, spec, event.Row - node.Bounds.Y)
                |> rowIdentity node spec
                |> Option.bind (Some >> target)
            | _ when not node.Element.PointerRowKeys.IsEmpty ->
                let row = event.Row - node.Bounds.Y

                List.tryItem row node.Element.PointerRowKeys
                |> Option.flatten
                |> Option.bind (fun key -> target (Some(row, Some key, "")))
            | _ -> target None)

    let activeClickOwner root event target =
        UiLayout.tryFind (fun candidate -> UiPointer.SameOwner(target.Owner, candidate)) (UiFocus.scopeOf root)
        |> Option.filter (fun owner -> pointerHit event owner = target.Hit)
        |> Option.filter (fun owner ->
            match target.Row, owner.Element.Node with
            | Some(index, _, _), ListBox spec -> rowIdentity owner spec index = target.Row
            | Some(index, key, _), _ -> List.tryItem index owner.Element.PointerRowKeys = Some key
            | None, _ -> true)

    let copyRange currentScope (range: FrameRange) =
        pointer <- None

        if
            currentScope = range.Scope
            && presentation.MatchesText(range.Snapshot, range.Anchor, range.Endpoint)
        then
            range.Snapshot.Extract(range.Anchor, range.Endpoint)
            |> Option.iter (fun text ->
                pointer <- Some(FrameSelected range)
                onCopyFrameText |> Option.iter (fun copy -> copy text))

    let clickCount scope point identity =
        let now = Stopwatch.GetTimestamp()

        let sameIdentity prior =
            match prior, identity with
            | Control a, Control b -> UiPointer.SameOwner(a.Owner, b.Owner) && a.Row = b.Row && a.Hit = b.Hit
            | Word(a, b, text), Word(c, d, next) -> a = c && b = d && text = next
            | _ -> false

        let count =
            match lastClick with
            | Some(time, prior, priorScope, priorIdentity, count) when
                prior = point
                && priorScope = scope
                && sameIdentity priorIdentity
                && Stopwatch.GetElapsedTime(time, now).TotalMilliseconds < 450.
                ->
                count + 1
            | _ -> 1

        lastClick <- Some(now, point, scope, identity, count)
        count

    let stationary current event (displayed: PresentedLayout) (press: PointerPress) snapshot finish =
        let bindingsFor = bind displayed.View
        let currentScope = scopeOf current

        if press.Scope = displayed.Scope && press.Scope = currentScope then
            let path =
                match List.tryLast press.Path with
                | Some root when obj.ReferenceEquals(root, displayed.PointerRoot) -> press.Path
                | _ -> hitPath event displayed

            let resolve (binding: Bindings -> _) (target: ClickTarget) =
                clickTarget bindingsFor event displayed.View binding path
                |> Option.filter (fun candidate ->
                    UiPointer.SameOwner(target.Owner, candidate.Owner)
                    && target.Row = candidate.Row
                    && target.Hit = candidate.Hit)
                |> Option.bind (fun _ -> activeClickOwner current event target)
                |> Option.filter (fun _ -> (bindingsFor target.Owner).AcceptClick(mouseArgs press.Event target.Owner 1))
                |> Option.bind (fun owner ->
                    if
                        Option.isSome finish
                        || (match owner.Element.Node with
                            | Canvas _ -> true
                            | _ -> false)
                    then
                        Some target.Handler
                    else
                        binding (bindingsFor owner))
                |> Option.map (fun handler -> { target with Handler = handler })

            let point = position event

            match press.Outside with
            | Some dismiss ->
                lastClick <- None

                match outsideClick displayed.PointerRoot path with
                | Some _ -> dismiss ()
                | None -> ()
            | None ->
                let click = press.Click |> Option.bind (resolve _.Click)
                let double = press.DoubleClick |> Option.bind (resolve _.DoubleClick)

                let word =
                    match press.Click, press.DoubleClick, snapshot with
                    | None, None, Some(snapshot: CellSelection.Snapshot) ->
                        snapshot.WordAt point
                        |> Option.filter (fun (anchor, endpoint) ->
                            presentation.MatchesText(snapshot, anchor, endpoint))
                        |> Option.bind (fun (anchor, endpoint) ->
                            snapshot.Extract(anchor, endpoint)
                            |> Option.map (fun text ->
                                Word(anchor, endpoint, text),
                                {
                                    Snapshot = snapshot
                                    Anchor = anchor
                                    Endpoint = endpoint
                                    Scope = press.Scope
                                }))
                    | _ -> None

                let identity =
                    double
                    |> Option.orElse click
                    |> Option.map Control
                    |> Option.orElseWith (fun () -> Option.map fst word)

                let clicks =
                    match press.Event.Button, identity with
                    | Left, Some identity -> clickCount press.Scope point identity
                    | _ ->
                        lastClick <- None
                        1

                let handle target =
                    target.Handler(mouseArgs press.Event target.Owner clicks)

                match if clicks >= 2 then double else None with
                | Some target -> handle target
                | None ->
                    finish |> Option.iter (fun complete -> complete ())
                    click |> Option.iter handle

                    if clicks = 2 then
                        word |> Option.iter (snd >> copyRange currentScope)

    let mouseEvent (event: MouseEvent) =
        match presentation.Displayed with
        | None -> ()
        | Some displayed ->
            let bindingsFor = bind displayed.View
            let point = position event
            let moved (press: PointerPress) = point <> position press.Event

            let sameButton button =
                event.Button = button || event.Button = NoButton

            cancelChangedScope displayed.Scope

            if displayed.Scope.Surface <> pointerScope () then
                clearFrameSelection ()

            match event.Action, pointer with
            | (Drag | Move), Some(OwnedDrag(press, drag, owner, changed)) when sameButton press.Event.Button ->
                if changed || moved press then
                    let current = prepare ()

                    match activeOwner current owner with
                    | Some next when press.Scope = scopeOf current ->
                        pointer <- Some(OwnedDrag(press, drag, next, true))
                        lastClick <- None
                        drag.Move(mouseArgs event next 1)
                    | _ -> pointer <- None
            | (Drag | Move), Some(Pending(press, snapshot)) when sameButton press.Event.Button && moved press ->
                lastClick <- None

                pointer <-
                    snapshot
                    |> Option.map (fun value ->
                        FrameDrag
                            {
                                Snapshot = value
                                Anchor = position press.Event
                                Endpoint = point
                                Scope = press.Scope
                            })
            | (Drag | Move), Some(FrameDrag range) when sameButton Left ->
                pointer <- Some(FrameDrag { range with Endpoint = point })
            | Press, Some(OwnedDrag(press, drag, owner, _)) when event.Button = WheelUp || event.Button = WheelDown ->
                drag.Wheel
                |> Option.iter (fun wheel ->
                    let current = prepare ()

                    match activeOwner current owner with
                    | Some next when press.Scope = scopeOf current ->
                        pointer <- Some(OwnedDrag(press, drag, next, true))
                        lastClick <- None
                        let delta = if event.Button = WheelUp then -3 else 3
                        wheel delta (mouseArgs event next 1)
                    | _ -> pointer <- None)
            | Release, Some(OwnedDrag(press, drag, owner, changed)) when sameButton press.Event.Button ->
                pointer <- None
                let current = prepare ()

                match activeOwner current owner with
                | Some next when press.Scope = scopeOf current ->
                    let args = mouseArgs event next 1

                    if changed || moved press then
                        lastClick <- None

                        drag.Finish args
                    elif press.Event.Button = Right then
                        drag.Finish args

                        press.Click
                        |> Option.iter (fun target -> target.Handler(mouseArgs press.Event target.Owner 1))
                    else
                        stationary current event displayed press None (Some(fun () -> drag.Finish args))
                | _ -> ()
            | Release, Some(Pending(press, snapshot)) when sameButton press.Event.Button ->
                pointer <- None

                if moved press then
                    lastClick <- None

                    snapshot
                    |> Option.iter (fun value ->
                        let current = prepare ()

                        copyRange
                            (scopeOf current)
                            {
                                Snapshot = value
                                Anchor = position press.Event
                                Endpoint = point
                                Scope = press.Scope
                            })
                else
                    let current = prepare ()
                    stationary current event displayed press snapshot None
            | Release, Some(FrameDrag range) when sameButton Left ->
                let current = prepare ()
                copyRange (scopeOf current) { range with Endpoint = point }
            | Press, (None | Some(Pending _ | FrameSelected _)) when event.Button = WheelUp || event.Button = WheelDown ->
                let delta = if event.Button = WheelUp then -3 else 3

                hitPath event displayed
                |> List.tryPick (fun node -> (bindingsFor node).Wheel |> Option.map (fun handler -> handler, node))
                |> Option.iter (fun (handler, node) -> handler delta (mouseArgs event node 1))
            | Press, _ when event.Button = Left || event.Button = Right || event.Button = Middle ->
                pointer <- None

                if event.Button <> Left then
                    lastClick <- None

                let path = hitPath event displayed
                let outside = outsideClick displayed.PointerRoot path

                if displayed.Scope.Surface = pointerScope () then
                    let divider =
                        match path with
                        | {
                              Element = { Node = ListBox spec; Key = key }
                              Bounds = bounds
                          } :: _ ->
                            displayed.View.ListIndexAt(key, spec, event.Row - bounds.Y)
                            |> spec.Dividers.Contains
                        | _ -> false

                    if event.Button = Left && outside.IsNone && not divider then
                        match path with
                        | {
                              Element = { Node = Button { Focusable = false } }
                          } :: _ -> ()
                        | _ ->
                            path
                            |> List.tryFind (fun node -> UiLayout.isFocusable node.Element)
                            |> Option.filter (fun node ->
                                displayed.Targets |> List.exists (fun target -> target.Key = node.Element.Key))
                            |> Option.iter (fun node ->
                                updateFocus (fun state ->
                                    { state with
                                        FocusedKey = node.Element.Key
                                    }))

                    let click, double, drag =
                        match event.Button, outside with
                        | _, Some _ -> None, None, None
                        | Left, None ->
                            Some(fun (b: Bindings) -> b.Click),
                            Some(fun (b: Bindings) -> b.DoubleClick),
                            Some(fun (b: Bindings) -> b.Drag)
                        | Right, None -> Some(fun b -> b.RightClick), None, Some(fun b -> b.RightDrag)
                        | _ -> None, None, None

                    let press =
                        {
                            Event = event
                            Path = path
                            Scope = displayed.Scope
                            Outside = outside
                            Click =
                                click
                                |> Option.bind (fun binding ->
                                    clickTarget bindingsFor event displayed.View binding path)
                            DoubleClick =
                                double
                                |> Option.bind (fun binding ->
                                    clickTarget bindingsFor event displayed.View binding path)
                        }

                    let owned =
                        drag
                        |> Option.bind (fun binding ->
                            path
                            |> List.tryPick (fun node ->
                                binding (bindingsFor node)
                                |> Option.bind (fun start -> start (mouseArgs event node 1))
                                |> Option.map (fun session -> session, node)))

                    match owned, outside with
                    | Some(session, owner), _ -> pointer <- Some(OwnedDrag(press, session, owner, false))
                    | None, _ when event.Button = Left ->
                        let snapshot = onCopyFrameText |> Option.bind (fun _ -> presentation.SnapshotText())
                        pointer <- Some(Pending(press, snapshot))
                    | None, Some _ -> pointer <- Some(Pending(press, None))
                    | None, None ->
                        press.Click
                        |> Option.iter (fun target -> target.Handler(mouseArgs event target.Owner 1))
            | _ -> ()

    let mutable hovered: (PointerScope * string) option = None

    let movePointer (mouse: MouseEvent) =
        let layout =
            presentation.Displayed
            |> Option.filter (fun displayed -> displayed.Scope.Surface = pointerScope ())

        let previous = (interaction ()).Hover
        let hover = ValueSome(struct (mouse.Column, mouse.Row))
        updateInteraction (fun state -> { state with Hover = hover })

        let mutable changed = false

        let target =
            layout
            |> Option.bind (fun displayed ->
                let path column row =
                    UiLayout.pathAt column row displayed.PointerRoot
                    |> Option.defaultValue []
                    |> List.rev

                let current = path mouse.Column mouse.Row

                let hit column row nodes =
                    nodes
                    |> List.tryPick (UiLayout.hoverTarget displayed.View column row >> ValueOption.toOption)

                if previous <> hover then
                    let prior =
                        previous
                        |> ValueOption.toOption
                        |> Option.bind (fun struct (column, row) -> hit column row (path column row))

                    changed <- prior <> hit mouse.Column mouse.Row current

                current
                |> List.tryPick (fun node ->
                    (bind displayed.View node).HoverEnter
                    |> Option.map (fun enter -> (displayed.Scope, node.Element.Key), enter)))

        let key = Option.map fst target
        let entered = key <> hovered
        hovered <- key

        if entered then
            target |> Option.iter (fun (_, enter) -> enter ())

        entered || changed

    static member SameOwner(owner: Arranged, candidate: Arranged) =
        let original, current = owner.Element, candidate.Element

        original.Key = current.Key
        && (original.Key <> ""
            || (owner.Bounds.X, owner.Bounds.Y) = (candidate.Bounds.X, candidate.Bounds.Y))
        && (match original.Node, current.Node with
            | Button before, Button after ->
                before.Label = after.Label
                && before.Framed = after.Framed
                && before.Focusable = after.Focusable
            | ListBox before, ListBox after -> before.StateKey original.Key = after.StateKey current.Key
            | Label(before, _), Label(after, _) -> before = after
            | Canvas _, Canvas _ -> original.Key <> "" || obj.ReferenceEquals(original, current)
            | Edit(_, before), Edit(_, after) ->
                before = after && (original.Key <> "" || obj.ReferenceEquals(original, current))
            | _ -> obj.ReferenceEquals(original, current))

    member _.ScopeOf root = scopeOf root
    member _.ClearSelection() = clearFrameSelection ()

    member _.Reset() =
        hovered <- None
        pointer <- None
        clearFrameSelection ()

    member _.Active =
        match pointer with
        | Some(Pending _ | OwnedDrag _ | FrameDrag _) -> true
        | _ -> false

    member _.Move mouse = movePointer mouse
    member _.Dispatch event = mouseEvent event

    member _.Highlight(root, buffer, selectionStyle) =
        cancelChangedScope (scopeOf root)

        match pointer with
        | Some(FrameDrag range | FrameSelected range) ->
            range.Snapshot.Highlight(buffer, range.Anchor, range.Endpoint, selectionStyle)
        | _ -> ()
