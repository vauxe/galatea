module Galatea.App.TerminalTestFixture

open System
open System.Diagnostics
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.Terminal
open Galatea.Tui

let isComposerBorder (line: string) =
    line.StartsWith('╭')
    && line.EndsWith('╮')
    && (line.Substring(1, line.Length - 2) |> Seq.forall ((=) '─'))

/// A color as the test terminal shows it.
[<Struct>]
type TestColor =
    {
        R: byte
        G: byte
        B: byte
    }

    static member FromRgb(r, g, b) = { R = r; G = g; B = b }

/// A screen cell with its drawn colors; a null color is the terminal default.
[<NoComparison>]
type TestCell =
    {
        Text: string
        Foreground: Nullable<TestColor>
        Background: Nullable<TestColor>
        Attributes: TextAttributes
    }

    static member FromCell(cell: Cell) =
        let color value =
            match value with
            | Default -> Nullable()
            | Rgb(r, g, b) -> Nullable(TestColor.FromRgb(r, g, b))
            | Indexed index ->
                let r, g, b = ColorPalette.rgbOfIndex index
                Nullable(TestColor.FromRgb(r, g, b))

        {
            Text = cell.Text
            Foreground = color cell.Style.Foreground
            Background = color cell.Style.Background
            Attributes = cell.Style.Attributes
        }

/// The focused control: its key and screen bounds.
type TestFocus = { MetricName: string; Bounds: Rect }

/// Match a page-local control name when the journey does not know the instance ID.
let matchesMetric (expected: string) (actual: string) =
    actual = expected
    || (PanelKeyScope.tryOwner expected = None
        && PanelKeyScope.tryOwner actual <> None
        && actual.Substring(actual.IndexOf(':') + 1) = expected)

/// The composed layout and terminal cells from the same successful commit.
type TestFrame internal (timing: UiFrameTiming, layout: PresentedLayout, screen: VirtualTerminal) =
    let columns, lines = screen.Width, screen.Height
    let cells = Array2D.init lines columns (fun y x -> screen[x, y])
    let rows = Array.init lines screen.RowText
    let text = String.Join("\n", rows)

    let cursor =
        let struct (x, y) = screen.Cursor
        if screen.CursorVisible then Some(x, y) else None

    let find key =
        UiLayout.tryFind (fun node -> node.Element.Key = key) layout.Root

    let focusedNode () =
        if layout.FocusedKey = "" then
            None
        else
            find layout.FocusedKey

    let focusedEditor () =
        focusedNode ()
        |> Option.bind (fun node ->
            match node.Element.Node with
            | Edit(spec, false) -> Some spec.Editor
            | _ -> None)

    member _.CompositionSequence = layout.CompositionSequence
    member _.Timing = timing
    member _.Size = struct (columns, lines)
    member _.Screen = text

    member _.ScreenContains(expected: string) =
        rows
        |> Array.exists (fun row -> row.Contains(expected, StringComparison.Ordinal))

    member _.FindText(label: string, ?within: Rect) =
        let screen = layout.Root.Bounds
        let area = within |> Option.map screen.Intersect |> Option.defaultValue screen

        seq { area.Y .. area.Bottom - 1 }
        |> Seq.tryPick (fun y ->
            let row =
                if area.X = 0 && area.Width = columns then
                    rows[y]
                else
                    seq {
                        for x in area.X .. area.Right - 1 do
                            let cell = cells[y, x].Text

                            if x < area.Right - 1 || x + TextWidth.measure cell <= area.Right then
                                yield cell
                    }
                    |> String.Concat

            let index = row.IndexOf(label, StringComparison.Ordinal)

            if index < 0 || label.Length = 0 then
                None
            else
                let mutable x = area.X
                let mutable offset = index

                while offset >= cells[y, x].Text.Length do
                    offset <- offset - cells[y, x].Text.Length
                    x <- x + 1

                Some(x, y))

    member _.Cell(x, y) =
        if x >= 0 && y >= 0 && x < columns && y < lines then
            Some(TestCell.FromCell cells[y, x])
        else
            None

    member _.TerminalCursor = cursor

    member _.FocusedNode =
        UiFocus.target layout.FocusedKey layout.Targets
        |> Option.map (fun target ->
            {
                MetricName = target.Key
                Bounds = target.Bounds
            })

    member _.FocusedRegion = UiFocus.region layout.FocusedKey layout.Root

    member _.FocusedEditor =
        focusedEditor () |> Option.map (fun editor -> editor.Text, editor.Cursor)

    member _.FocusedSelection =
        focusedEditor ()
        |> Option.filter _.HasSelection
        |> Option.map (fun editor ->
            let struct (_, finish) = editor.Selection
            editor.SelectedText, finish)

    member _.FocusedListItem =
        focusedNode ()
        |> Option.bind (fun node ->
            match node.Element.Node with
            | ListBox spec when not spec.Items.IsEmpty -> spec.TryItem(layout.View.ListIndex(layout.FocusedKey, spec))
            | _ -> None)

    member private _.Element(key: string) =
        find key
        |> Option.orElseWith (fun () ->
            layout.Targets
            |> List.choose (fun target -> PanelKeyScope.tryOwner target.Key)
            |> List.distinct
            |> List.tryPick (fun id ->
                let scope: PanelKeyScope = { id = id }
                find (scope.key key)))

    member this.Bounds(key: string) = this.Element key |> Option.map _.Bounds

    member this.ClippedBounds(key: string) =
        this.Element key
        |> Option.map _.Clip
        |> Option.filter (fun bounds -> bounds.Width > 0 && bounds.Height > 0)

    member this.ClickPoint(key: string) =
        this.Element key
        |> Option.bind (fun node ->
            let clip = node.Clip

            seq {
                for y in clip.Y .. clip.Bottom - 1 do
                    for x in clip.X .. clip.Right - 1 -> x, y
            }
            |> Seq.tryFind (fun (x, y) ->
                UiLayout.pathAt x y layout.PointerRoot
                |> Option.exists (List.exists (fun hit -> obj.ReferenceEquals(hit, node)))))

    member internal _.ChooseDisplayed(key, choose) =
        find key |> Option.bind (fun node -> choose node layout.View)

/// A terminal in memory for the real client, with observations published on the UI loop.
type TestPresentation(device: TestTerminalDevice) =
    [<VolatileField>]
    let mutable app: UiApp option = None

    let published = Event<TestFrame>()
    let mutable nextActivity: Action | null = null

    [<VolatileField>]
    let mutable frame: TestFrame option = None

    new
        (
            ?width: int,
            ?height: int,
            ?background: byte * byte * byte,
            ?kitty: bool,
            ?sixel: bool,
            ?beforeWrite: string -> CancellationToken -> unit,
            ?afterWrite: string -> CancellationToken -> unit
        ) =
        TestPresentation(
            TestTerminalDevice(
                defaultArg width 80,
                defaultArg height 24,
                ?background = background,
                ?kitty = kitty,
                ?sixel = sixel,
                ?beforeWrite = beforeWrite,
                ?afterWrite = afterWrite
            )
        )

    member _.Device = device :> ITerminalDevice

    member internal _.CommitFrame(timing, layout: PresentedLayout) =
        device.ReadFrame(timing, layout.Root.Bounds, fun screen -> TestFrame(timing, layout, screen))
        |> Option.iter (fun next ->
            frame <- Some next
            published.Trigger next)

    member _.Attach(ui: UiApp) = app <- Some ui
    member internal this.Attachments = this.Attach, this.CommitFrame

    member _.OnNextActivity action =
        Volatile.Write(&nextActivity, Action action)

    member _.Activity() =
        Interlocked.Exchange(&nextActivity, null)
        |> Option.ofObj
        |> Option.iter _.Invoke()

    member _.App = app
    member _.Frame = frame
    member _.Resize(columns: int, lines: int) = device.Resize(columns, lines)
    member _.Push(value: string) = device.Push value
    member _.Output = device.Output
    member this.Rendered = Regex.Replace(this.Output, "\u001b\\[[0-?]*[ -/]*[@-~]", "")
    member _.Screen = frame |> Option.map _.Screen |> Option.defaultValue ""

    member _.ScreenContains(expected: string) =
        frame |> Option.exists _.ScreenContains(expected)

    member _.Cell(x, y) = frame |> Option.bind _.Cell(x, y)
    member _.FocusedNode = frame |> Option.bind _.FocusedNode
    member _.FocusedRegion = frame |> Option.bind _.FocusedRegion
    member _.FocusedEditor = frame |> Option.bind _.FocusedEditor
    member _.FocusedSelection = frame |> Option.bind _.FocusedSelection
    member _.TerminalCursor = frame |> Option.bind _.TerminalCursor
    member _.FocusedListItem = frame |> Option.bind _.FocusedListItem
    member _.Bounds(key: string) = frame |> Option.bind _.Bounds(key)

    member this.FocusBounds =
        this.FocusedNode
        |> Option.map (fun node -> sprintf "%s %O" node.MetricName node.Bounds)
        |> Option.toList

    member _.WaitForFrame
        (description: string, choose: TestFrame -> 'T option, cancellation: CancellationToken, ?timeout: TimeSpan)
        =
        task {
            let result =
                TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)

            let limit = defaultArg timeout (TimeSpan.FromSeconds 5.)

            let fail () =
                let current = frame

                failtestf
                    "Expected %s. Focus=%O region=%O editor=%O. Screen:\n%s"
                    description
                    (current |> Option.bind _.FocusedNode)
                    (current |> Option.bind _.FocusedRegion)
                    (current |> Option.bind _.FocusedEditor)
                    (current |> Option.map _.Screen |> Option.defaultValue "")

            let check next =
                if not result.Task.IsCompleted then
                    try
                        choose next |> Option.iter (fun value -> result.TrySetResult value |> ignore)
                    with error ->
                        // A failing test predicate belongs to its waiter, outside the UI loop.
                        result.TrySetException error |> ignore

            use _subscription = published.Publish.Subscribe check
            frame |> Option.iter check

            try
                return! result.Task.WaitAsync(limit, cancellation)
            with
            | :? TimeoutException
            | :? OperationCanceledException when not result.Task.IsFaulted -> return fail ()
        }

    member this.WaitForBounds(key: string, cancellation: CancellationToken) =
        this.WaitForFrame($"control {key}", _.Bounds(key), cancellation)

    member this.WaitForDisplayed(key: string, choose: Arranged -> UiViewState -> 'T option, cancellation) =
        this.WaitForFrame($"matching displayed element {key}", _.ChooseDisplayed(key, choose), cancellation)

    member this.WaitForDisplayedEditor(key: string, text: string, cancellation: CancellationToken) =
        this.WaitForDisplayed(
            key,
            (fun node _ ->
                match node.Element.Node with
                | Edit(spec, false) when spec.Editor.Text = text && node.Clip.Width > 0 && node.Clip.Height > 0 ->
                    Some node.Clip
                | _ -> None),
            cancellation
        )

    member this.WaitForNoBounds(key: string, cancellation: CancellationToken) =
        this.WaitForFrame(
            $"control {key} to disappear",
            (fun frame -> if frame.Bounds(key).IsNone then Some() else None),
            cancellation
        )

    member this.WaitForFocusedMetric(expected: string, cancellation: CancellationToken) =
        this.WaitForFrame(
            $"focused control {expected}",
            (fun frame ->
                frame.FocusedNode
                |> Option.filter (fun node -> matchesMetric expected node.MetricName)
                |> Option.map ignore),
            cancellation
        )

    member this.WaitForPanelScope(cancellation: CancellationToken) =
        this.WaitForFrame(
            "instance-scoped focus",
            (fun frame ->
                frame.FocusedNode
                |> Option.bind (fun node -> PanelKeyScope.tryOwner node.MetricName)
                |> Option.map (fun owner -> { id = owner })),
            cancellation
        )

    member this.WaitForFocusedRegion(expected: string, cancellation: CancellationToken) =
        this.WaitForFrame(
            $"focused region {expected}",
            (fun frame -> if frame.FocusedRegion = Some expected then Some() else None),
            cancellation
        )

    member private this.TabTo(expected: string, current: unit -> string option, cancellation: CancellationToken) =
        task {
            let elapsed = System.Diagnostics.Stopwatch.StartNew()
            let limit = TimeSpan.FromSeconds 5.

            let waitForFocusChange previous =
                task {
                    while (this.FocusedNode |> Option.map _.MetricName) = previous
                          && elapsed.Elapsed < limit do
                        do! Task.Delay(1, cancellation)

                    return ()
                }

            do! waitForFocusChange None
            let mutable steps = 0
            let mutable focused = current ()

            while focused <> Some expected && steps < 64 && elapsed.Elapsed < limit do
                cancellation.ThrowIfCancellationRequested()
                let previous = this.FocusedNode |> Option.map _.MetricName
                this.Push("\t")
                do! waitForFocusChange previous
                steps <- steps + 1
                focused <- current ()

            return
                Expect.equal
                    focused
                    (Some expected)
                    (sprintf
                        "Tab reaches %s after %d steps; focus=%O. Screen:\n%s"
                        expected
                        steps
                        this.FocusBounds
                        this.Screen)
        }

    member this.TabToRegion(expected: string, cancellation: CancellationToken) =
        task { return! this.TabTo(expected, (fun () -> this.FocusedRegion), cancellation) }

    member this.TabToMetric(expected: string, cancellation: CancellationToken) =
        task {
            let current () =
                this.FocusedNode
                |> Option.map (fun node ->
                    if matchesMetric expected node.MetricName then
                        expected
                    else
                        node.MetricName)

            return! this.TabTo(expected, current, cancellation)
        }

    member this.WaitForEditorCursor(expected: int, cancellation: CancellationToken) =
        this.WaitForFrame(
            $"editor cursor {expected}",
            (fun frame ->
                if (frame.FocusedEditor |> Option.map snd) = Some expected then
                    Some()
                else
                    None),
            cancellation,
            timeout = TimeSpan.FromSeconds 3.
        )

    member this.WaitFor(value: string, cancellation: CancellationToken) =
        this.WaitForFrame(
            $"screen text {value}",
            (fun frame -> if frame.ScreenContains value then Some() else None),
            cancellation
        )

    member this.WaitForAbsent(value: string, cancellation: CancellationToken) =
        this.WaitForFrame(
            $"screen text {value} to disappear",
            (fun frame -> if frame.ScreenContains value then None else Some()),
            cancellation
        )

    /// Poll a condition that can change without a new frame; without a timeout, the token bounds the wait.
    member this.WaitUntil
        (description: string, condition: unit -> bool, cancellation: CancellationToken, ?timeout: TimeSpan)
        =
        task {
            let limit = defaultArg timeout Timeout.InfiniteTimeSpan
            let elapsed = Stopwatch.StartNew()

            while not (condition ()) do
                if
                    cancellation.IsCancellationRequested
                    || (limit <> Timeout.InfiniteTimeSpan && elapsed.Elapsed >= limit)
                then
                    failtestf
                        "Expected %s. Focus=%O region=%O editor=%O. Screen:\n%s"
                        description
                        this.FocusedNode
                        this.FocusedRegion
                        this.FocusedEditor
                        this.Screen

                do! Task.Delay 20
        }

    member this.PostAndWaitForFrame(update, cancellation: CancellationToken) =
        task {
            let posted =
                TaskCompletionSource<int64>(TaskCreationOptions.RunContinuationsAsynchronously)

            let ui = this.App.Value

            ui.Post(fun () ->
                update ()
                posted.SetResult(ui.CompositionSequence))

            let! previous = posted.Task.WaitAsync cancellation

            return!
                this.WaitForFrame(
                    "frame composed after posted update",
                    (fun frame ->
                        if frame.CompositionSequence > previous then
                            Some frame
                        else
                            None),
                    cancellation
                )
        }

    member this.ClickAt(x, y) =
        let x, y = x + 1, y + 1
        this.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)

    member this.ClickFrame(description, choose, cancellation: CancellationToken) =
        task {
            let! x, y = this.WaitForFrame(description, choose, cancellation)
            this.ClickAt(x, y)
        }

    member this.ClickControl(key: string, cancellation: CancellationToken, ?whenFrame: TestFrame -> bool) =
        this.ClickFrame(
            $"visible control {key}",
            (fun frame ->
                if whenFrame |> Option.forall (fun matches -> matches frame) then
                    frame.ClickPoint key
                else
                    None),
            cancellation
        )

    member this.ClickText(label: string, cancellation: CancellationToken, ?whenFrame: TestFrame -> bool) =
        this.ClickFrame(
            $"visible text {label}",
            (fun frame ->
                if whenFrame |> Option.forall (fun matches -> matches frame) then
                    frame.FindText label
                else
                    None),
            cancellation
        )

/// Run a view on a test terminal until the token is cancelled.
let startView (presentation: TestPresentation) (view: unit -> Element) (cancellation: CancellationToken) =
    let app =
        UiApp(
            presentation.Device,
            (fun () -> UiFrame.Plain(view ())),
            frameCommitted = presentation.CommitFrame,
            userActivity = presentation.Activity
        )

    presentation.Attach app
    app, app.RunAsync cancellation

/// Wait for a view started with `startView` to finish after cancellation.
let stopView (app: UiApp) (running: Task) =
    task {
        app.Stop()
        do! running.WaitAsync(TimeSpan.FromSeconds 5.)
    }
