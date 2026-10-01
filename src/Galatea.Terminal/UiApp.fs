namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Diagnostics
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks

/// The byte stream and window of one terminal. Implementations put input in
/// raw mode on `Start` and restore it on `Stop`.
type ITerminalDevice =
    /// The window size in columns and rows.
    abstract Size: struct (int * int)
    abstract Start: unit -> unit
    abstract Stop: unit -> unit
    /// Wait for input; an empty array means input has ended.
    abstract Read: CancellationToken -> Task<byte array>
    abstract Write: string -> unit

    [<CLIEvent>]
    abstract Resized: IEvent<unit>

/// A device that describes its own environment, such as a test terminal,
/// instead of the process environment variables.
type ITerminalEnvironment =
    abstract Variable: name: string -> string option

/// What the terminal reported about itself at startup.
type TerminalCapabilities =
    {
        Background: (byte * byte * byte) option
        Foreground: (byte * byte * byte) option
        /// Enhanced keyboard flags the terminal supports, when it answered.
        KeyboardFlags: int option
        /// DECRQM setting for color palette update notifications (mode 2031).
        ColorUpdateMode: int option
        SynchronizedOutput: bool
        Name: string
        Output: OutputOptions
    }

    static member Unknown =
        { Background = None
          Foreground = None
          KeyboardFlags = None
          ColorUpdateMode = None
          SynchronizedOutput = false
          Name = ""
          Output = OutputOptions.Conservative }

module TerminalCapabilities =
    /// Output features from the environment and the terminal's answers.
    let output (environment: string -> string option) (synchronized: bool) (name: string) =
        let value name =
            environment name |> Option.defaultValue ""

        let program = value "TERM_PROGRAM"
        let term = value "TERM"
        let colorTerm = value "COLORTERM"

        let multiplexed =
            value "TMUX" <> "" || term.StartsWith("screen", StringComparison.Ordinal)

        let modern =
            [ "ghostty"; "kitty"; "WezTerm"; "iTerm.app"; "vscode" ]
            |> List.exists (fun known -> program.Equals(known, StringComparison.OrdinalIgnoreCase))
            || value "KITTY_WINDOW_ID" <> ""
            || value "WT_SESSION" <> ""
            || [ "ghostty"; "kitty"; "WezTerm"; "foot"; "iTerm" ]
               |> List.exists (fun known -> name.Contains(known, StringComparison.OrdinalIgnoreCase))

        let depth =
            if colorTerm = "truecolor" || colorTerm = "24bit" || modern then
                TrueColor
            elif term = "linux" || term = "dumb" || term = "vt100" then
                Palette16
            else
                Palette256

        { ColorDepth = depth
          SynchronizedOutput = synchronized
          Hyperlinks = term <> "linux" && term <> "dumb" && program <> "Apple_Terminal"
          StyledUnderlines = modern && not multiplexed }

type private Message =
    | Input of InputEvent list
    | Resize
    | Invalidate
    | Run of (unit -> unit)
    | Finish

type private PointerCapture =
    { Drag: DragSession
      DragOwner: Arranged
      Click: (MouseArgs * (MouseArgs -> unit) * Arranged) option }

/// Runs an element view on a terminal: draws frames when state changes and
/// dispatches input to the focused element and its ancestors.
///
/// All handlers and the view run on one loop. Other threads use `Post` or
/// `Invalidate`. `RunAsync` restores the terminal when it returns and may be
/// called again afterwards, for example after handing the terminal to another
/// program; focus and view state are kept.
type UiApp
    (
        device: ITerminalDevice,
        view: unit -> Element,
        ?themeFor: TerminalCapabilities -> Theme,
        ?environment: string -> string option,
        ?gate: obj,
        ?interaction: unit -> UiInteractionState,
        ?onInteractionChange: UiInteractionState -> unit
    ) =
    let themeFor = defaultArg themeFor (fun _ -> Theme.Plain)
    let gate = defaultArg gate (obj ())

    let mutable fallback: string -> FocusTarget list -> FocusTarget option =
        fun _ _ -> None

    let mutable focusChanged: FocusTarget option -> unit = ignore
    let mutable reportedFocus: FocusTarget option = None
    let mutable preparedFocus = ""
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

    let environment =
        match environment, box device with
        | Some lookup, _ -> lookup
        | None, (:? ITerminalEnvironment as described) -> described.Variable
        | None, _ -> fun (name: string) -> Environment.GetEnvironmentVariable name |> Option.ofObj

    let messageGate = obj ()
    let mutable messages = Channel.CreateUnbounded<Message>()
    let mutable theme = Theme.Plain
    let mutable capabilities: TerminalCapabilities option = None
    let mutable focusRequest: (FocusTarget list -> FocusTarget option) option = None
    let mutable arranged: Arranged option = None
    // Pointer coordinates describe the frame the user could see, even when
    // earlier queued input has prepared a newer, unpainted keyboard view.
    let mutable presented: Arranged option = None
    let mutable presentedTargets: FocusTarget list = []
    let mutable presentedView = UiViewState.Empty
    let mutable pointerView: UiViewState option = None

    let inputView () =
        pointerView |> Option.defaultWith (fun () -> (interaction ()).View)

    let mutable targets: FocusTarget list = []
    let mutable previous: Frame voption = ValueNone
    let mutable pointerCapture: PointerCapture option = None
    let mutable lastPress = struct (0L, -1, -1, 0)
    let mutable pushedKeyboard = false
    let mutable managesColorUpdates = false
    let mutable running = false
    let mutable stopRequested = 0
    let mutable invalidated = 0
    let bindings = Dictionary<Arranged, Bindings>(HashIdentity.Reference)

    let post message =
        lock messageGate (fun () -> messages.Writer.TryWrite message |> ignore)

    // Probe before changing any mode. Unknown modes also use xterm's private
    // save/restore extension; on terminals supporting neither, cleanup uses
    // conventional shell defaults because the original state is unknowable.
    let ownedModes = [ 1049; 25; 1000; 1002; 1003; 1006; 2004; 1004; 2026 ]
    let mutable originalModes: Map<int, int> = Map.empty

    let setMode mode enabled =
        sprintf "\u001b[?%d%c" mode (if enabled then 'h' else 'l')

    let saveModes =
        ownedModes
        |> List.map (fun mode -> sprintf "\u001b[?%ds" mode)
        |> String.concat ""

    let enterModes () =
        ownedModes
        |> List.filter (fun mode -> mode <> 2026)
        |> List.choose (fun mode ->
            let enabled = mode <> 25

            match originalModes |> Map.tryFind mode with
            | Some 3
            | Some 4 -> None
            | Some setting when (setting = 1) = enabled -> None
            | _ -> Some(setMode mode enabled))
        |> String.concat ""

    let leaveModes () =
        let restore mode =
            match originalModes |> Map.tryFind mode with
            | Some 1 -> setMode mode true
            | Some 2 -> setMode mode false
            | Some 3
            | Some 4 -> ""
            | _ -> setMode mode (mode = 25) + sprintf "\u001b[?%dr" mode

        "\u001b[0m" + (List.rev ownedModes |> List.map restore |> String.concat "")

    let probeQueries =
        "\u001b[?u\u001b]11;?\u001b\\\u001b]10;?\u001b\\\u001b[?2031$p"
        + (ownedModes
           |> List.map (fun mode -> sprintf "\u001b[?%d$p" mode)
           |> String.concat "")
        + "\u001b[>0q\u001b[c"

    let colorQueries = "\u001b]11;?\u001b\\\u001b]10;?\u001b\\"

    /// The layer content that receives keys: the topmost modal layer, or the root.
    let rec scope (node: Arranged) =
        let nested = node.Children |> List.choose scope |> List.tryLast

        match nested, node.Element.Node with
        | Some found, _ -> Some found
        | None, Layers layers ->
            List.zip layers node.Children
            |> List.filter (fun (layer, _) -> layer.Modal)
            |> List.tryLast
            |> Option.map snd
        | _ -> None

    let scopeOf root = scope root |> Option.defaultValue root

    let modalLayer root =
        let rec find (node: Arranged) =
            match node.Element.Node with
            | Layers layers ->
                let own =
                    List.zip layers node.Children
                    |> List.filter (fun (layer, _) -> layer.Modal)
                    |> List.tryLast

                node.Children |> List.choose find |> List.tryLast |> Option.orElse own
            | _ -> node.Children |> List.choose find |> List.tryLast

        find root

    let chain () =
        match arranged with
        | None -> []
        | Some root ->
            match UiLayout.path (interaction ()).FocusedKey root with
            | Some path -> path
            | None -> [ root ]

    let rec focusControl =
        { new IFocusControl with
            member _.FocusNext() = move 1
            member _.FocusPrevious() = move -1

            member _.Focus key =
                updateInteraction (fun state -> { state with FocusedKey = key }) }

    and move direction =
        if not targets.IsEmpty then
            let index =
                targets
                |> List.tryFindIndex (fun target -> target.Key = (interaction ()).FocusedKey)
                |> Option.defaultValue -1

            let next =
                if index < 0 then
                    if direction > 0 then 0 else targets.Length - 1
                else
                    (index + direction + targets.Length) % targets.Length

            updateInteraction (fun state ->
                { state with
                    FocusedKey = targets[next].Key })

    let rowsOf (spec: EditSpec) key =
        let columns =
            match (inputView ()).EditorColumns.TryGetValue key with
            | true, value -> value
            | _ -> 80

        EditorLayout.geometry spec.Editor.Text columns spec.Wrap

    let editorOffset (offsets: UiViewState) (spec: EditSpec) key (args: MouseArgs) =
        let geometry = rowsOf spec key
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

    let verticalMove (spec: EditSpec) key delta extend =
        let editor = spec.Editor
        let geometry = rowsOf spec key
        let rows = geometry.Rows
        let row = EditorLayout.rowOf rows editor.Cursor
        let target = row + delta

        let column =
            editor.PreferredColumn
            |> Option.defaultWith (fun () -> EditorLayout.columnAt geometry row editor.Cursor editor.Text)

        let offset =
            if target < 0 then 0
            elif target >= rows.Length then editor.Length
            else EditorLayout.hitAt geometry target column editor.Text

        spec.OnChange(editor.SetVerticalCursor(offset, column, extend))
        true

    let rec currentEditor key (element: Element) =
        match element.Node with
        | Edit spec when element.Key = key -> Some spec
        | _ ->
            match element.Node with
            | Stack(_, children)
            | Flow children -> children |> List.tryPick (currentEditor key)
            | Layers layers -> layers |> List.tryPick (fun layer -> currentEditor key layer.Content)
            | Padded(_, _, _, _, child)
            | Bordered(_, child)
            | Painted(_, child)
            | Scroll child
            | Placed(_, _, child) -> currentEditor key child
            | _ -> None

    /// A control's own input handling, before element configuration.
    let defaults (node: Arranged) (target: Bindings) =
        let element = node.Element
        let key = element.Key

        match element.Node with
        | Button spec ->
            target.Bind(KeyPress.Of Key.Enter, spec.Activate, "activate")
            target.Bind(KeyPress.Of Key.Space, spec.Activate, "activate")
            target.Click <- Some(fun _ -> spec.Activate())
        | Scroll _ when key <> "" ->
            target.Wheel <-
                Some(fun delta _ ->
                    match node.Children with
                    | child :: _ ->
                        let maximum = max 0 (child.Bounds.Height - node.Bounds.Height)

                        let current =
                            (interaction ()).View.Scrolls |> Map.tryFind key |> Option.defaultValue 0

                        let next = max 0 (min maximum (current + delta))

                        if next <> current then
                            updateInteraction (fun state ->
                                { state with
                                    View = state.View.WithManualScroll(key, next) })
                    | [] -> ())
        | ListBox spec when not spec.Items.IsEmpty ->
            let current () =
                (interaction ()).View.ListIndex(key, spec)

            let go index =
                let next, index = (interaction ()).View.MoveList(key, spec, index)
                updateInteraction (fun state -> { state with View = next })
                spec.OnFocus index

            let page = max 1 (node.Bounds.Height - 1)
            target.Bind(KeyPress.Of Key.Up, (fun () -> go (current () - 1)))
            target.Bind(KeyPress.Of Key.Down, (fun () -> go (current () + 1)))
            target.Bind(KeyPress.Of Key.PageUp, (fun () -> go (current () - page)))
            target.Bind(KeyPress.Of Key.PageDown, (fun () -> go (current () + page)))
            target.Bind(KeyPress.Of Key.Home, (fun () -> go 0))
            target.Bind(KeyPress.Of Key.End, (fun () -> go (spec.Items.Length - 1)))
            let activate () = spec.OnActivate(current ())
            target.Bind(KeyPress.Of Key.Enter, activate, "activate")
            target.Bind(KeyPress.Of Key.Space, activate, "activate")

            target.Click <-
                Some(fun args ->
                    let top =
                        match (inputView ()).Scrolls.TryGetValue key with
                        | true, value -> value
                        | _ -> 0

                    let index = top + args.LocalRow

                    if index >= 0 && index < spec.Items.Length then
                        go index
                        spec.OnActivate index)

            target.Wheel <- Some(fun delta _ -> go (current () + delta))
        | Edit spec ->
            let editor = spec.Editor

            let pointerEditor () =
                currentEditor key (view ())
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
            bind (KeyPress.Of Key.Up) (fun () -> verticalMove spec key -1 false |> ignore)
            bind (KeyPress.Of Key.Down) (fun () -> verticalMove spec key 1 false |> ignore)
            bind (KeyPress.Of(Key.Up, shift)) (fun () -> verticalMove spec key -1 true |> ignore)
            bind (KeyPress.Of(Key.Down, shift)) (fun () -> verticalMove spec key 1 true |> ignore)
            bind (KeyPress.Of Key.Backspace) (fun () -> spec.OnChange(editor.DeleteBackward()))
            bind (KeyPress.Of Key.Delete) (fun () -> spec.OnChange(editor.DeleteForward()))
            bind (KeyPress.Of(Key.Backspace, ctrl)) (fun () -> spec.OnChange(editor.DeleteWordBackward()))
            bind (KeyPress.Of(Key.Delete, ctrl)) (fun () -> spec.OnChange(editor.DeleteWordForward()))

            if spec.Multiline then
                target.Bind(KeyPress.Of Key.Enter, (fun () -> spec.OnChange(editor.Insert "\n")), "newline")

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
                    match currentEditor key (view ()) with
                    | Some current when obj.ReferenceEquals(current.Editor, editor) ->
                        current.OnChange(current.Editor.SetCursor(editorOffset (inputView ()) current key args))
                    | _ -> ())

            target.DoubleClick <-
                Some(fun args ->
                    pointerEditor ()
                    |> Option.iter (fun current ->
                        current.OnChange(current.Editor.SelectWordAt(editorOffset (inputView ()) spec key args))))

            target.Wheel <-
                Some(fun delta _ ->
                    let rows = (rowsOf spec key).Rows
                    let height = max 1 node.Bounds.Height

                    let top =
                        match (interaction ()).View.Scrolls.TryGetValue key with
                        | true, value -> value
                        | _ -> 0

                    updateInteraction (fun state ->
                        { state with
                            View =
                                (interaction ())
                                    .View.WithScroll(key, max 0 (min (max 0 (rows.Length - height)) (top + delta))) }))

            target.Drag <-
                Some(fun args ->
                    pointerEditor ()
                    |> Option.map (fun current ->
                        let mutable selected =
                            current.Editor.SetCursor(editorOffset (inputView ()) spec key args)

                        current.OnChange selected

                        { Move =
                            fun moved ->
                                match currentEditor key (view ()) with
                                | Some current when obj.ReferenceEquals(current.Editor, selected) ->
                                    let height = max 1 moved.Bounds.Height

                                    if moved.LocalRow < 0 || moved.LocalRow >= height then
                                        let rows = (rowsOf current key).Rows

                                        let top =
                                            match (interaction ()).View.Scrolls.TryGetValue key with
                                            | true, value -> value
                                            | _ -> 0

                                        let delta = if moved.LocalRow < 0 then -1 else 1

                                        updateInteraction (fun state ->
                                            { state with
                                                View =
                                                    (interaction ())
                                                        .View.WithScroll(
                                                            key,
                                                            max 0 (min (max 0 (rows.Length - height)) (top + delta))
                                                        ) })

                                    let clamped =
                                        { moved with
                                            LocalRow = max 0 (min (height - 1) moved.LocalRow) }

                                    selected <-
                                        selected.SetCursor(
                                            editorOffset (interaction ()).View current key clamped,
                                            true
                                        )

                                    current.OnChange selected
                                | _ -> ()
                          Finish = ignore }))
        | _ -> ()

    let bindingsFor (node: Arranged) =
        match bindings.TryGetValue node with
        | true, existing -> existing
        | _ ->
            let created = Bindings(focusControl, node.Bounds)
            defaults node created

            for configure in node.Element.Configure do
                configure created

            bindings[node] <- created
            created

    let resolveFocus root =
        let active = scopeOf root
        targets <- UiLayout.focusables active ""

        match focusRequest with
        | Some request ->
            match request targets with
            | Some target ->
                updateInteraction (fun state -> { state with FocusedKey = target.Key })
                focusRequest <- None
            | None -> ()
        | None -> ()

        match targets |> List.tryFind (fun target -> target.Key = (interaction ()).FocusedKey) with
        | Some target ->
            updateInteraction (fun state ->
                { state with
                    FocusedRegion = target.Region })

            updateInteraction (fun state ->
                { state with
                    FocusedBounds = target.Bounds })
        | None ->
            // A relabeled control keeps its place; otherwise the region chooses.
            let samePlace =
                targets
                |> List.tryFind (fun target ->
                    target.Region = (interaction ()).FocusedRegion
                    && target.Bounds.X = (interaction ()).FocusedBounds.X
                    && target.Bounds.Y = (interaction ()).FocusedBounds.Y)

            match
                samePlace
                |> Option.orElseWith (fun () -> fallback (interaction ()).FocusedRegion targets)
                |> Option.orElse (List.tryHead targets)
            with
            | Some target ->
                updateInteraction (fun state -> { state with FocusedKey = target.Key })

                updateInteraction (fun state ->
                    { state with
                        FocusedRegion = target.Region })

                updateInteraction (fun state ->
                    { state with
                        FocusedBounds = target.Bounds })
            | None -> ()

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

            if (interaction ()).FocusedKey <> preparedFocus then
                updateInteraction (fun state ->
                    { state with
                        View = state.View.ClearManualScrolls() })

            let first =
                UiLayout.arrange (interaction ()).View (interaction ()).FocusedKey element bounds bounds

            let before = (interaction ()).FocusedKey
            resolveFocus first

            // Re-arrange when focus moved so a scrolling area can reveal it.
            let root =
                if (interaction ()).FocusedKey <> before then
                    updateInteraction (fun state ->
                        { state with
                            View = state.View.ClearManualScrolls() })

                    UiLayout.arrange (interaction ()).View (interaction ()).FocusedKey element bounds bounds
                else
                    first

            preparedFocus <- (interaction ()).FocusedKey

            updateInteraction (fun state ->
                { state with
                    View = UiPrepare.update (interaction ()).View root })

            let resolved =
                targets |> List.tryFind (fun target -> target.Key = (interaction ()).FocusedKey)

            if resolved <> reportedFocus then
                reportedFocus <- resolved
                focusChanged resolved

            arranged <- Some root

            layoutPrepared (fun key ->
                UiLayout.tryFind (fun node -> node.Element.Key = key) root
                |> Option.map _.Bounds)

            bindings.Clear()
            root, width, height)

    let render () =
        let output =
            lock gate (fun () ->
                let root, width, height = prepare ()
                let buffer = CellBuffer(width, height)

                let focusPath = HashSet<Arranged>(HashIdentity.Reference)

                UiLayout.path (interaction ()).FocusedKey root
                |> Option.iter (List.iter (focusPath.Add >> ignore))

                let cursor =
                    UiDraw.draw
                        theme
                        (interaction ()).View
                        (interaction ()).FocusedKey
                        focusPath
                        (interaction ()).Hover
                        theme.Text
                        buffer
                        root

                let frame = { Cells = buffer; Cursor = cursor }

                let options =
                    capabilities
                    |> Option.map _.Output
                    |> Option.defaultValue OutputOptions.Conservative

                let output = FrameOutput.render options previous frame

                previous <- ValueSome frame
                presented <- Some root
                presentedTargets <- UiLayout.focusables (scopeOf root) ""
                presentedView <- (interaction ()).View
                arranged <- Some root
                bindings.Clear()
                output)

        if output <> "" then
            device.Write output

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
            UiLayout.tryFind (fun current -> obj.ReferenceEquals(current.Element, owner.Element)) (scopeOf root)
        else
            UiLayout.path owner.Element.Key (scopeOf root)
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
        match presented with
        | None -> ()
        | Some root ->
            match event.Action, event.Button with
            | Move, _ ->
                updateInteraction (fun state ->
                    { state with
                        Hover = ValueSome(struct (event.Column, event.Row)) })
            | Drag, _ ->
                updateInteraction (fun state ->
                    { state with
                        Hover = ValueSome(struct (event.Column, event.Row)) })

                match pointerCapture with
                | Some capture ->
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
                | None -> ()
            | Release, (Left | NoButton) ->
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
            | Release, _ -> ()
            | Press, button ->
                if button = Left || button = Right || button = Middle then
                    pointerCapture <- None

                let path =
                    UiLayout.pathAt event.Column event.Row root |> Option.defaultValue [ root ]

                let deepest = path |> List.rev

                // Pointer input outside a modal layer's content dismisses it.
                let outside =
                    match modalLayer root with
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
                        presentedTargets |> List.exists (fun target -> target.Key = node.Element.Key))
                    |> Option.iter (fun node ->
                        updateInteraction (fun state ->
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
                                    { Drag = session
                                      DragOwner = owner
                                      Click = Some(mouseArgs event node clicks, handler, node) }
                        | Some(session, owner), None ->
                            pointerCapture <-
                                Some
                                    { Drag = session
                                      DragOwner = owner
                                      Click = None }
                        | None, Some(handler, node) -> handler (mouseArgs event node clicks)
                        | None, None -> ()
                | _, Right ->
                    deepest
                    |> List.tryPick (fun node ->
                        (bindingsFor node).RightClick |> Option.map (fun handler -> handler, node))
                    |> Option.iter (fun (handler, node) -> handler (mouseArgs event node 1))
                | _ -> ()

    let applyReply (current: TerminalCapabilities) reply =
        match reply with
        | ColorReport(-2, r, g, b) ->
            { current with
                Background = Some(r, g, b) }
        | ColorReport(-1, r, g, b) ->
            { current with
                Foreground = Some(r, g, b) }
        | KeyboardFlags flags ->
            { current with
                KeyboardFlags = Some flags }
        | ModeReport(2031, setting) ->
            { current with
                ColorUpdateMode = Some setting }
        | ModeReport(2026, setting) ->
            { current with
                SynchronizedOutput = setting = 1 || setting = 2 }
        | TerminalName name -> { current with Name = name }
        | _ -> current

    let dispatch (event: InputEvent) =
        lock gate (fun () ->
            match event with
            | KeyInput press ->
                prepare () |> ignore
                keyEvent press
            | TextInput text -> textEvent text
            | Paste text ->
                prepare () |> ignore
                pasteEvent text
            | MouseInput mouse ->
                pointerView <- Some presentedView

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
                    device.Write colorQueries
            | Reply(ModeReport(2031, setting) as reply) ->
                capabilities <- capabilities |> Option.map (fun current -> applyReply current reply)

                if setting = 2 && not managesColorUpdates then
                    managesColorUpdates <- true
                    device.Write "\u001b[?2031h"
            | Reply((ColorReport(-1, _, _, _) | ColorReport(-2, _, _, _)) as reply) ->
                match capabilities with
                | Some current ->
                    let updated = applyReply current reply

                    if updated <> current then
                        capabilities <- Some updated
                        theme <- themeFor updated
                        previous <- ValueNone
                | None -> ()
            | FocusChange _
            | Reply _ -> ())

    /// Enhanced keyboard reporting is skipped where it is known to misbehave:
    /// VS Code under WSL breaks dead keys with it.
    let keyboardAllowed () =
        let value name =
            environment name |> Option.defaultValue ""

        not (value "TERM_PROGRAM" = "vscode" && value "WSL_DISTRO_NAME" <> "")

    /// Publish derived layout preparation after bounds are available, before drawing.
    member _.LayoutPrepared
        with set (callback: (string -> Rect option) -> unit) = layoutPrepared <- callback

    member _.FocusChanged
        with set (callback: FocusTarget option -> unit) = focusChanged <- callback

    member _.Theme = theme

    /// Reapply the host's appearance preference without restarting terminal modes.
    member this.RefreshTheme() =
        lock gate (fun () ->
            theme <- themeFor (capabilities |> Option.defaultValue TerminalCapabilities.Unknown)
            previous <- ValueNone)

        this.Invalidate()

    /// Request a frame from any thread.
    member _.Invalidate() =
        lock messageGate (fun () ->
            if Interlocked.Exchange(&invalidated, 1) = 0 then
                messages.Writer.TryWrite Invalidate |> ignore)

    /// Run an action on the loop, from any thread.
    member _.Post(action: unit -> unit) = post (Run action)

    /// End `RunAsync` after the current message.
    member _.Stop() =
        Interlocked.Exchange(&stopRequested, 1) |> ignore
        post Finish

    member _.Capabilities =
        capabilities |> Option.defaultValue TerminalCapabilities.Unknown

    member _.Size = device.Size
    member _.FocusedKey = (interaction ()).FocusedKey
    member _.Targets = targets

    member _.FocusedTarget =
        targets |> List.tryFind (fun target -> target.Key = (interaction ()).FocusedKey)

    member this.FocusedRegion =
        match arranged with
        | None -> None
        | Some root ->
            UiLayout.path (interaction ()).FocusedKey root
            |> Option.bind (fun path ->
                path
                |> List.rev
                |> List.tryPick (fun node ->
                    if node.Element.Region <> "" then
                        Some node.Element.Region
                    else
                        None))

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
        updateInteraction (fun state -> { state with FocusedKey = key })
        focusRequest <- None

    /// Focus the first element matching a predicate: now, when the current
    /// frame has one, so the next key reaches it; otherwise after the next frame.
    member this.FocusWhere(predicate: FocusTarget -> bool) = this.FocusBy(List.tryFind predicate)

    /// Choose the element to focus from the current targets, or from the
    /// next frame's targets when none is chosen now.
    member _.FocusBy(choose: FocusTarget list -> FocusTarget option) =
        match choose targets with
        | Some target ->
            updateInteraction (fun state -> { state with FocusedKey = target.Key })
            focusRequest <- Some choose
        | None -> focusRequest <- Some choose

    /// Choose a replacement when the focused element disappears, from the
    /// region it was in and the frame's targets.
    member _.Fallback
        with set (value: string -> FocusTarget list -> FocusTarget option) = fallback <- value

    /// The bounds of any element with a key in the last frame.
    member _.Bounds(key: string) =
        presented
        |> Option.bind (UiLayout.tryFind (fun node -> node.Element.Key = key))
        |> Option.map _.Bounds

    member _.FocusNext() = move 1
    member _.FocusPrevious() = move -1
    member _.Running = running

    /// Draw every cell again on the next frame.
    member this.RequestFullRepaint() =
        previous <- ValueNone
        this.Invalidate()

    member this.RunAsync(cancellation: CancellationToken) : Task =
        task {
            Interlocked.Exchange(&stopRequested, 0) |> ignore

            // The first frame uses current state, so an invalidation queued before
            // this run is already covered. Keep channel replacement and its flag
            // reset atomic with requests from other threads.
            lock messageGate (fun () ->
                messages <- Channel.CreateUnbounded<Message>(UnboundedChannelOptions(SingleReader = true))
                Interlocked.Exchange(&invalidated, 0) |> ignore)

            use stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            use _resize = device.Resized.Subscribe(fun () -> post Resize)
            let mutable entered = false
            managesColorUpdates <- false

            try
                device.Start()
                running <- true
                entered <- true
                originalModes <- Map.empty
                device.Write saveModes

                let mutable readerError: exn option = None

                let reader =
                    task {
                        let decoder = InputDecoder()

                        try
                            let mutable reading = true

                            while reading && not stop.IsCancellationRequested do
                                let read = device.Read stop.Token

                                // A lone Escape becomes a key after a short quiet period.
                                let! ready =
                                    if decoder.HasLoneEscape then
                                        Task.WhenAny(read, Task.Delay(30, stop.Token))
                                    else
                                        Task.FromResult(read :> Task)

                                if not (obj.ReferenceEquals(ready, read)) then
                                    post (Input(decoder.Flush()))

                                let! bytes = read

                                if bytes.Length = 0 then
                                    reading <- false
                                    post Finish
                                else
                                    match decoder.Feed(ReadOnlySpan bytes) with
                                    | [] -> ()
                                    | events -> post (Input events)
                        with
                        | :? OperationCanceledException when stop.IsCancellationRequested -> ()
                        | error ->
                            readerError <- Some error
                            post Finish
                    }

                let waiting = List<Message>()
                let mutable finishRequested = false

                device.Write probeQueries
                let mutable found = TerminalCapabilities.Unknown
                let deadline = Stopwatch.GetTimestamp()
                let mutable answered = false
                let mutable sawDeviceAttributes = false

                while not answered && Stopwatch.GetElapsedTime(deadline).TotalMilliseconds < 300. do
                    let remaining = 300. - Stopwatch.GetElapsedTime(deadline).TotalMilliseconds

                    use timeout =
                        new CancellationTokenSource(TimeSpan.FromMilliseconds(max 1. remaining))

                    use linked =
                        CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stop.Token)

                    try
                        match! messages.Reader.ReadAsync linked.Token with
                        | Input events ->
                            for event in events do
                                match event with
                                | Reply(DeviceAttributes _) -> sawDeviceAttributes <- true
                                | Reply(ModeReport(mode, setting) as reply) ->
                                    if List.contains mode ownedModes then
                                        originalModes <- originalModes.Add(mode, setting)

                                    found <- applyReply found reply
                                | Reply reply -> found <- applyReply found reply
                                | other -> waiting.Add(Input [ other ])

                            answered <-
                                sawDeviceAttributes
                                && found.ColorUpdateMode.IsSome
                                && originalModes.Count = ownedModes.Length
                        | Finish ->
                            finishRequested <- true
                            answered <- true
                        | other -> waiting.Add other
                    with :? OperationCanceledException ->
                        answered <- true

                if not finishRequested then
                    device.Write(enterModes ())

                let output =
                    TerminalCapabilities.output environment found.SynchronizedOutput found.Name

                capabilities <- Some { found with Output = output }
                theme <- themeFor capabilities.Value

                let current = capabilities.Value

                if not finishRequested && current.ColorUpdateMode = Some 2 then
                    managesColorUpdates <- true
                    device.Write "\u001b[?2031h"

                if not finishRequested && current.KeyboardFlags.IsSome && keyboardAllowed () then
                    device.Write "\u001b[>1u"
                    pushedKeyboard <- true

                previous <- ValueNone
                render ()

                let mutable finished = finishRequested
                let mutable dirty = false
                let buffered = Queue<Message>(waiting)
                let mutable pendingInput: InputEvent list = []
                let mutable pendingText: (string * int) option = None

                let handle next =
                    match next with
                    | Input events -> pendingInput <- events
                    | Resize ->
                        previous <- ValueNone
                        dirty <- true
                    | Invalidate -> dirty <- true
                    | Run action ->
                        action ()
                        dirty <- true
                    | Finish -> finished <- true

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

                let mutable lastFrame = Stopwatch.GetTimestamp()

                while not finished
                      && not cancellation.IsCancellationRequested
                      && Volatile.Read(&stopRequested) = 0 do
                    let elapsed = Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds

                    if dirty && elapsed >= 16. then
                        Interlocked.Exchange(&invalidated, 0) |> ignore
                        render ()
                        lastFrame <- Stopwatch.GetTimestamp()
                        dirty <- false

                    if pendingText.IsSome || not pendingInput.IsEmpty then
                        let started = Stopwatch.GetTimestamp()
                        let mutable handled = 0

                        while (pendingText.IsSome || not pendingInput.IsEmpty)
                              && handled < 64
                              && Stopwatch.GetElapsedTime(started).TotalMilliseconds < 8.
                              && Volatile.Read(&stopRequested) = 0 do
                            dispatch (nextInput ())

                            handled <- handled + 1
                            dirty <- true
                    else
                        let mutable message = Unchecked.defaultof<Message>

                        if buffered.Count > 0 then
                            message <- buffered.Dequeue()
                        elif not (messages.Reader.TryRead(&message)) then
                            if dirty then
                                let remaining = max 0. (16. - Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds)
                                let wait = messages.Reader.WaitToReadAsync(stop.Token).AsTask()

                                let! _ = Task.WhenAny(wait, Task.Delay(TimeSpan.FromMilliseconds remaining, stop.Token))

                                ()
                            else
                                try
                                    let! next = messages.Reader.ReadAsync stop.Token
                                    message <- next
                                with :? OperationCanceledException ->
                                    finished <- true

                        if not (obj.ReferenceEquals(message, null)) then
                            handle message

                stop.Cancel()

                do! reader
                readerError |> Option.iter raise
            finally
                stop.Cancel()

                try
                    if managesColorUpdates then
                        try
                            device.Write "\u001b[?2031l"
                        with _ ->
                            ()

                        managesColorUpdates <- false

                    if pushedKeyboard then
                        try
                            device.Write "\u001b[<u"
                        with _ ->
                            ()

                        pushedKeyboard <- false

                    if entered then
                        try
                            device.Write(leaveModes ())
                        with _ ->
                            ()
                finally
                    try
                        device.Stop()
                    finally
                        running <- false
                        pointerCapture <- None
        }

/// A terminal in memory for tests: input is pushed as text, output is applied
/// to a `VirtualTerminal`, and capability queries receive configured answers.
type TestTerminalDevice
    (
        width: int,
        height: int,
        ?background: byte * byte * byte,
        ?foreground: byte * byte * byte,
        ?keyboard: bool,
        ?synchronized: bool,
        ?colorUpdates: bool,
        ?colorUpdateSetting: int,
        ?modeReports: bool
    ) =
    let screen = VirtualTerminal(width, height)
    let gate = obj ()
    let input = Channel.CreateUnbounded<byte array>()
    let resized = Event<unit>()
    let log = System.Text.StringBuilder()
    let mutable answered = 0
    let mutable size = struct (width, height)
    let mutable started = 0
    let mutable reportedBackground = background
    let mutable reportedForeground = foreground

    let reply () =
        let queries = screen.Queries

        for query in queries |> List.skip answered do
            let answer =
                match query with
                | "OSC 11" ->
                    reportedBackground
                    |> Option.map (fun (r, g, b) ->
                        sprintf "\u001b]11;rgb:%02x%02x/%02x%02x/%02x%02x\u001b\\" r r g g b b)
                | "OSC 10" ->
                    reportedForeground
                    |> Option.map (fun (r, g, b) ->
                        sprintf "\u001b]10;rgb:%02x%02x/%02x%02x/%02x%02x\u001b\\" r r g g b b)
                | "keyboard flags" when defaultArg keyboard false -> Some "\u001b[?0u"
                | "DECRQM 2026" ->
                    Some(
                        if defaultArg synchronized true then
                            if screen.ModeEnabled 2026 then
                                "\u001b[?2026;1$y"
                            else
                                "\u001b[?2026;2$y"
                        else
                            "\u001b[?2026;0$y"
                    )
                | "DECRQM 2031" ->
                    let setting =
                        defaultArg colorUpdateSetting (if defaultArg colorUpdates false then 2 else 0)

                    Some(sprintf "\u001b[?2031;%d$y" setting)
                | query when
                    defaultArg modeReports true
                    && query.StartsWith("DECRQM ", StringComparison.Ordinal)
                    ->
                    let mode =
                        Int32.Parse(query.Substring 7, Globalization.CultureInfo.InvariantCulture)

                    let setting = if screen.ModeEnabled mode then 1 else 2
                    Some(sprintf "\u001b[?%d;%d$y" mode setting)
                | "device attributes" -> Some "\u001b[?62;22c"
                | _ -> None

            answer
            |> Option.iter (fun text -> input.Writer.TryWrite(Text.Encoding.UTF8.GetBytes text) |> ignore)

        answered <- queries.Length

    member _.Push(text: string) =
        input.Writer.TryWrite(Text.Encoding.UTF8.GetBytes text) |> ignore

    member _.PushBytes(bytes: byte array) = input.Writer.TryWrite bytes |> ignore

    member _.SetColors(background: byte * byte * byte, foreground: byte * byte * byte) =
        lock gate (fun () ->
            reportedBackground <- Some background
            reportedForeground <- Some foreground)

    member _.Resize(columns: int, rows: int) =
        lock gate (fun () ->
            size <- struct (columns, rows)
            screen.Resize(columns, rows))

        resized.Trigger()

    /// End input, as closing the terminal does.
    member _.Close() = input.Writer.TryComplete() |> ignore

    /// Read the screen under the device lock.
    member _.Read(reader: VirtualTerminal -> 'T) = lock gate (fun () -> reader screen)

    member this.Text = this.Read _.Text

    member this.Contains(text: string) =
        this.Read(fun screen -> screen.Contains text)

    member this.Cell(column, row) =
        this.Read(fun screen -> screen[column, row])

    /// Every byte of output written so far.
    member _.Output = lock gate (fun () -> log.ToString())

    /// How many times the terminal was put in raw mode.
    member _.Starts = started

    /// Environment variables the test terminal reports; by default a
    /// 24-bit color xterm outside a multiplexer.
    member val Environment: Map<string, string> =
        Map [ "TERM", "xterm-256color"; "COLORTERM", "truecolor" ] with get, set

    interface ITerminalEnvironment with
        member this.Variable name = this.Environment.TryFind name

    interface ITerminalDevice with
        member _.Size = lock gate (fun () -> size)

        member _.Start() =
            Interlocked.Increment(&started) |> ignore

        member _.Stop() = ()

        member _.Read(cancellation) =
            task {
                let mutable result = None

                while result.IsNone do
                    let! more = input.Reader.WaitToReadAsync(cancellation)

                    if not more then
                        result <- Some [||]
                    else
                        let mutable chunk = [||]

                        if input.Reader.TryRead(&chunk) then
                            result <- Some chunk

                return result.Value
            }

        member _.Write(text: string) =
            lock gate (fun () ->
                log.Append text |> ignore
                screen.Apply text
                reply ())

        [<CLIEvent>]
        member _.Resized = resized.Publish
