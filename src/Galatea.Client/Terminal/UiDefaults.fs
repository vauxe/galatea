namespace Galatea.Terminal

module internal UiDefaults =
    let rec private currentEditor key masked (element: Element) =
        match element.Node with
        | Edit(spec, currentMask) when element.Key = key && currentMask = masked -> Some spec
        | Stack(_, children)
        | Flow children -> children |> List.tryPick (currentEditor key masked)
        | Layers layers -> layers |> List.tryPick (fun layer -> currentEditor key masked layer.Content)
        | Padded(_, _, _, _, child)
        | Bordered(_, child)
        | Painted(_, child)
        | FrostedScrim(_, _, child)
        | Scroll child
        | Placed(_, _, child) -> currentEditor key masked child
        | Empty
        | Label _
        | Canvas _
        | Button _
        | ListBox _
        | Edit _ -> None

    /// A control's own input handling, before element configuration.
    let bind
        (view: unit -> Element)
        (interaction: unit -> UiInteractionState)
        (inputView: UiViewState)
        updateInteraction
        (node: Arranged)
        (target: Bindings)
        =
        let element = node.Element
        let key = element.Key

        match element.Node with
        | Button spec ->
            target.Bind(KeyPress.Of Key.Enter, spec.Activate, BindingRole.Activate)
            target.Bind(KeyPress.Of Key.Space, spec.Activate, BindingRole.Activate)
            target.Bind(KeyPress.Of Key.Left, (fun () -> target.Focus.FocusHorizontal -1))
            target.Bind(KeyPress.Of Key.Right, (fun () -> target.Focus.FocusHorizontal 1))
            target.Bind(KeyPress.Of Key.Up, (fun () -> target.Focus.FocusVertical -1))
            target.Bind(KeyPress.Of Key.Down, (fun () -> target.Focus.FocusVertical 1))
            target.Click <- Some(fun _ -> spec.Activate())
        | Scroll _ when key <> "" ->
            let scroll delta =
                match node.Children with
                | child :: _ ->
                    let maximum = max 0 (child.Bounds.Height - node.Bounds.Height)

                    updateInteraction (fun state ->
                        let current = state.View.Scrolls |> Map.tryFind key |> Option.defaultValue 0
                        let next = max 0 (min maximum (current + delta))

                        if next = current then
                            state
                        else
                            { state with
                                View = state.View.WithManualScroll(key, next)
                            })
                | [] -> ()

            target.Wheel <- Some(fun delta _ -> scroll delta)

            if element.Focusable then
                for keyPress, delta in
                    [
                        Key.Up, -1
                        Key.Down, 1
                        Key.PageUp, -(max 1 (node.Bounds.Height - 1))
                        Key.PageDown, max 1 (node.Bounds.Height - 1)
                    ] do
                    target.Bind(KeyPress.Of keyPress, fun () -> scroll delta)
        | ListBox spec when not spec.Items.IsEmpty ->
            let current () =
                (interaction ()).View.ListIndex(key, spec)

            target.SelectedListIndex <- fun () -> Some(current ()) |> Option.filter spec.IsSelectable

            let go index =
                let next, index = (interaction ()).View.MoveList(key, spec, index)
                updateInteraction (fun state -> { state with View = next })
                spec.OnFocus index

            let seek start step =
                let rec loop index =
                    if index < 0 || index >= spec.Items.Length then None
                    elif spec.IsSelectable index then Some index
                    else loop (index + step)

                loop start

            let move delta =
                let step = if delta < 0 then -1 else 1
                let start = max 0 (min (spec.Items.Length - 1) (current () + delta))

                seek start step
                |> Option.orElseWith (fun () -> seek start -step)
                |> Option.iter go

            let vertical direction =
                match seek (current () + direction) direction with
                | Some index -> go index
                | None -> target.Focus.FocusVertical direction

            let page = max 1 (node.Bounds.Height - 1)
            target.Bind(KeyPress.Of Key.Up, (fun () -> vertical -1))
            target.Bind(KeyPress.Of Key.Down, (fun () -> vertical 1))
            target.Bind(KeyPress.Of Key.PageUp, (fun () -> move -page))
            target.Bind(KeyPress.Of Key.PageDown, (fun () -> move page))
            target.Bind(KeyPress.Of Key.Home, (fun () -> seek 0 1 |> Option.iter go))
            target.Bind(KeyPress.Of Key.End, (fun () -> seek (spec.Items.Length - 1) -1 |> Option.iter go))

            let activate () =
                let index = current ()

                if spec.IsSelectable index then
                    spec.OnActivate index

            target.Bind(KeyPress.Of Key.Enter, activate, BindingRole.Activate)
            target.Bind(KeyPress.Of Key.Space, activate, BindingRole.Activate)

            target.Click <-
                Some(fun args ->
                    let index = inputView.ListIndexAt(key, spec, args.LocalRow)

                    if spec.IsSelectable index then
                        go index

                        let handled = target.ListClick |> Option.exists (fun click -> click index args)

                        if not handled && spec.ActivateOnClick then
                            spec.OnActivate index)

            target.Wheel <- Some(fun delta _ -> move delta)
        | Edit(spec, masked) ->
            let editorColumns (view: UiViewState) =
                view.EditorColumns.TryFind key |> Option.defaultValue 80

            let rowsOf view (spec: EditSpec) =
                EditorLayout.geometryFor spec.Editor.Text (editorColumns view) spec.Wrap masked

            let editorOffset (offsets: UiViewState) (spec: EditSpec) (args: MouseArgs) =
                let geometry = rowsOf offsets spec
                let rows = geometry.Rows

                let top =
                    match offsets.Scrolls.TryGetValue key with
                    | true, value -> value
                    | _ -> 0

                let left =
                    match offsets.Horizontal.TryGetValue key with
                    | true, value -> value
                    | _ -> 0

                let index = max 0 (min (rows.Length - 1) (top + args.LocalRow))
                let column = max 0 (args.LocalColumn - TextWidth.measure spec.Prompt + left)
                EditorLayout.hitAt geometry index column spec.Editor.Text

            let verticalMove delta extend =
                spec.OnChange(
                    EditorLayout.moveVertical (editorColumns inputView) spec.Wrap masked delta extend spec.Editor
                )

            let scrollEditor rowCount height delta =
                updateInteraction (fun state ->
                    let top = state.View.Scrolls |> Map.tryFind key |> Option.defaultValue 0
                    let next = max 0 (min (max 0 (rowCount - height)) (top + delta))

                    { state with
                        View = state.View.WithScroll(key, next)
                    })

            let editor = spec.Editor

            let pointerEditor () =
                currentEditor key masked (view ())
                |> Option.filter (fun current -> current.Editor.Text = editor.Text)

            let bind (press: KeyPress) (action: unit -> unit) = target.Bind(press, action)
            let shift = Modifiers.Shift
            let ctrl = Modifiers.Ctrl
            bind (KeyPress.Of Key.Left) (fun () -> spec.OnChange(editor.MoveLeft()))
            bind (KeyPress.Of Key.Right) (fun () -> spec.OnChange(editor.MoveRight()))
            bind (KeyPress.Of(Key.Left, shift)) (fun () -> spec.OnChange(editor.MoveLeft true))
            bind (KeyPress.Of(Key.Right, shift)) (fun () -> spec.OnChange(editor.MoveRight true))
            bind (KeyPress.Of(Key.Left, ctrl)) (fun () -> spec.OnChange(editor.MoveWordLeft()))
            bind (KeyPress.Of(Key.Right, ctrl)) (fun () -> spec.OnChange(editor.MoveWordRight()))
            bind (KeyPress.Of(Key.Left, ctrl ||| shift)) (fun () -> spec.OnChange(editor.MoveWordLeft true))
            bind (KeyPress.Of(Key.Right, ctrl ||| shift)) (fun () -> spec.OnChange(editor.MoveWordRight true))
            bind (KeyPress.Of Key.Home) (fun () -> spec.OnChange(editor.MoveLineStart()))
            bind (KeyPress.Of Key.End) (fun () -> spec.OnChange(editor.MoveLineEnd()))
            bind (KeyPress.Of(Key.Home, shift)) (fun () -> spec.OnChange(editor.MoveLineStart true))
            bind (KeyPress.Of(Key.End, shift)) (fun () -> spec.OnChange(editor.MoveLineEnd true))
            bind (KeyPress.Of(Key.Home, ctrl)) (fun () -> spec.OnChange(editor.MoveDocumentStart()))
            bind (KeyPress.Of(Key.End, ctrl)) (fun () -> spec.OnChange(editor.MoveDocumentEnd()))
            bind (KeyPress.Of(Key.Home, ctrl ||| shift)) (fun () -> spec.OnChange(editor.MoveDocumentStart true))
            bind (KeyPress.Of(Key.End, ctrl ||| shift)) (fun () -> spec.OnChange(editor.MoveDocumentEnd true))

            if spec.Multiline then
                bind (KeyPress.Of Key.Up) (fun () -> verticalMove -1 false)
                bind (KeyPress.Of Key.Down) (fun () -> verticalMove 1 false)
                bind (KeyPress.Of(Key.Up, shift)) (fun () -> verticalMove -1 true)
                bind (KeyPress.Of(Key.Down, shift)) (fun () -> verticalMove 1 true)
            else
                bind (KeyPress.Of Key.Up) (fun () -> target.Focus.FocusVertical -1)
                bind (KeyPress.Of Key.Down) (fun () -> target.Focus.FocusVertical 1)

            bind (KeyPress.Of Key.Backspace) (fun () -> spec.OnChange(editor.DeleteBackward()))
            bind (KeyPress.Of Key.Delete) (fun () -> spec.OnChange(editor.DeleteForward()))
            bind (KeyPress.Of(Key.Backspace, ctrl)) (fun () -> spec.OnChange(editor.DeleteWordBackward()))
            bind (KeyPress.Of(Key.Delete, ctrl)) (fun () -> spec.OnChange(editor.DeleteWordForward()))

            if masked then
                bind (KeyPress.Of(Key.Character "U", ctrl)) (fun () -> spec.OnChange(editor.DeleteToLineStart()))
                bind (KeyPress.Of(Key.Character "W", ctrl)) (fun () -> spec.OnChange(editor.DeleteWordBackward()))
                bind (KeyPress.Of(Key.Character "_", ctrl)) ignore
                bind (KeyPress.Of(Key.Character "G", ctrl)) ignore

            if spec.Multiline then
                target.Bind(KeyPress.Of Key.Enter, (fun () -> spec.OnChange(editor.Insert "\n")), BindingRole.Newline)

            let clean (text: string) =
                let text = text.Replace("\r\n", "\n").Replace("\r", "\n")
                if spec.Multiline then text else text.Replace('\n', ' ')

            target.Text <-
                Some(fun text ->
                    spec.OnChange(editor.Insert(clean text))
                    true)

            target.TextBatch <- Some(fun text -> spec.OnChange(editor.Insert(clean text)))

            target.Paste <-
                Some(fun text ->
                    spec.OnChange(editor.Insert(clean text))
                    true)

            target.Click <-
                Some(fun args ->
                    // Drag already moved the cursor on press. A delayed click
                    // must not publish the old editor after intervening input.
                    match currentEditor key masked (view ()) with
                    | Some current when obj.ReferenceEquals(current.Editor, editor) ->
                        let placed = current.Editor.SetCursor(editorOffset inputView current args)

                        if not (obj.ReferenceEquals(placed, current.Editor)) then
                            current.OnChange placed
                    | _ -> ())

            let copySelection (editor: TextEditor) =
                if not masked && editor.HasSelection then
                    target.OnEditorPointerSelection
                    |> Option.iter (fun copy -> copy editor.SelectedText)

            target.DoubleClick <-
                Some(fun args ->
                    pointerEditor ()
                    |> Option.iter (fun current ->
                        let selected = current.Editor.SelectWordAt(editorOffset inputView spec args)
                        current.OnChange selected
                        copySelection selected))

            target.Wheel <-
                Some(fun delta _ ->
                    let rows = (rowsOf inputView spec).Rows
                    let height = max 1 node.Bounds.Height
                    scrollEditor rows.Length height delta)

            target.Drag <-
                Some(fun args ->
                    pointerEditor ()
                    |> Option.map (fun current ->
                        let mutable selected = current.Editor.SetCursor(editorOffset inputView spec args)

                        current.OnChange selected

                        let mutable last = struct (args.Column, args.Row)

                        let move (moved: MouseArgs) =
                            last <- struct (moved.Column, moved.Row)

                            match currentEditor key masked (view ()) with
                            | Some current when obj.ReferenceEquals(current.Editor, selected) ->
                                let height = max 1 moved.Bounds.Height

                                if moved.LocalRow < 0 || moved.LocalRow >= height then
                                    let rows = (rowsOf (interaction ()).View current).Rows
                                    let delta = if moved.LocalRow < 0 then -1 else 1
                                    scrollEditor rows.Length height delta

                                let clamped =
                                    { moved with
                                        LocalRow = max 0 (min (height - 1) moved.LocalRow)
                                    }

                                selected <-
                                    selected.SetCursor(editorOffset (interaction ()).View current clamped, true)

                                current.OnChange selected
                            | _ -> ()

                        {
                            Move = move
                            Wheel = None
                            Finish =
                                fun released ->
                                    if last <> struct (released.Column, released.Row) then
                                        move released

                                    match currentEditor key masked (view ()) with
                                    | Some current when obj.ReferenceEquals(current.Editor, selected) ->
                                        copySelection selected
                                    | _ -> ()
                        }))
        | _ -> ()
