module Galatea.App.TerminalInteractionTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Reflection
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.App.Transport
open Galatea.TestSupport
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let isComposerBorder (line: string) =
    line.StartsWith('╭')
    && line.EndsWith('╮')
    && (line.Substring(1, line.Length - 2) |> Seq.forall ((=) '─'))

let hasComposerBorder rows =
    rows
    |> Array.indexed
    |> Array.exists (fun (index, row) -> index > 0 && isComposerBorder row)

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

    let color value =
        match value with
        | Default -> Nullable()
        | Rgb(r, g, b) -> Nullable(TestColor.FromRgb(r, g, b))
        | Indexed index ->
            let r, g, b = ColorPalette.rgbOfIndex index
            Nullable(TestColor.FromRgb(r, g, b))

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
            let cell = cells[y, x]

            Some
                {
                    Text = cell.Text
                    Foreground = color cell.Style.Foreground
                    Background = color cell.Style.Background
                    Attributes = cell.Style.Attributes
                }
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

let private readRequest (reader: ClientConnectionFixture) cancellation = reader.ReadRequest cancellation

let private send (writer: ClientConnectionFixture) notification cancellation =
    task { return! writer.Notify(notification, cancellation) }

let private sendQuery (writer: ClientConnectionFixture) kind id (json: string) cancellation =
    task {
        use value = JsonDocument.Parse json

        return!
            (send
                writer
                ((if kind = "settings" && not (value.RootElement.TryGetProperty("entries") |> fst) then
                      ServerFrame.Reply(HostReply.Settings(id, SettingsFixtures.snapshot value.RootElement))
                  else
                      (if kind = "history" then
                           HistoryResponseFixtures.notification (writer.HistorySession id) (id, value.RootElement)
                       else
                           QueryResponseFixtures.notification (kind, id, value.RootElement))))
                cancellation)

    }

let private testSettings =
    """{"version":"v1","saved":{"kind":"openai","model":"echo"},"model_choices":["echo","review-model"],"reasoning_choices":[]}"""

let private expectRequest
    (reader: ClientConnectionFixture)
    (writer: ClientConnectionFixture)
    (presentation: TestPresentation)
    cancellation
    expected
    accept
    =
    let rec loop () =
        task {
            let! request =
                task {
                    try
                        return! (readRequest reader cancellation)
                    with :? OperationCanceledException ->
                        return failtestf "Expected %s. Screen: %s" expected presentation.Screen
                }


            if accept request then
                return request
            else
                match request with
                | Request.GetSession(id, target) ->
                    do! writer.Notify(writer.DetailReply(id, target), cancellation)
                    return! loop ()
                | SettingsRequest(id, body) when ClientJson.text "kind" body = "get" ->
                    do! sendQuery writer "settings" id testSettings cancellation
                    return! loop ()
                | HistoryRequest(id, _) ->
                    do! sendQuery writer "history" id """{"entries":[]}""" cancellation
                    return! loop ()
                | Request.Group(id, GroupRequest.List(None, None)) ->
                    do! writer.Notify(ServerFrame.Reply(HostReply.Group(id, GroupReply.Listed([], None))), cancellation)
                    return! loop ()
                | other -> return failtestf "Expected %s, got %O. Screen: %s" expected other presentation.Screen
        }

    loop ()

let private replyToModelDiscovery reader (writer: ClientConnectionFixture) presentation cancellation models =
    task {
        let! request =
            expectRequest reader writer presentation cancellation "OpenAI model discovery" (function
                | Request.Settings(_, SettingsRequest.AvailableModels(Some provider)) when provider.value = "openai" ->
                    true
                | _ -> false)

        let reply =
            match models with
            | Some slugs ->
                let models: AvailableModel list =
                    slugs
                    |> List.map (fun slug ->
                        {
                            slug = slug
                            display_name = slug
                            reasoning_levels = None
                            context_window = None
                            default_reasoning_level = None
                        })

                ServerFrame.Reply(
                    HostReply.AvailableModels(
                        Request.id request,
                        {
                            provider = Some "openai"
                            models = models
                        }
                    )
                )
            | None ->
                ServerFrame.Problem
                    {
                        owner = ProblemOwner.Request(Request.id request)
                        code = ProblemCode.Refused
                        text = "Fixture discovery offline."
                    }

        do! writer.Notify(reply, cancellation)
    }

let private completionTests =
    testList
        "unit"
        [
            testCase "completion transitions preserve the previous snapshot"
            <| fun _ ->
                let choices =
                    [
                        {
                            name = "Help"
                            description = "Help"
                            disabledReason = None
                            action = ClientAction.OpenShortcuts
                        }
                        {
                            name = "Sessions"
                            description = "Sessions"
                            disabledReason = None
                            action = ClientAction.OpenPanel PanelKind.Hub
                        }
                    ]

                let original = CommandCompletion.empty |> CommandCompletion.updateQuery "" choices
                let moved = original |> CommandCompletion.select 1
                let narrowed = original |> CommandCompletion.updateQuery "help" choices

                Expect.equal
                    (CommandCompletion.selected original |> Option.map _.name)
                    (Some "Help")
                    "original keeps index 0"

                Expect.equal
                    (CommandCompletion.selected moved |> Option.map _.name)
                    (Some "Sessions")
                    "moving returns a new value"

                Expect.equal
                    (CommandCompletion.matches narrowed |> List.map _.name)
                    [ "Help" ]
                    "querying returns independent filtered matches"

            testCase "completion keeps the selected command when choices reorder"
            <| fun _ ->
                let choice name =
                    {
                        name = name
                        description = name
                        disabledReason = None
                        action = name
                    }

                let moved =
                    CommandCompletion.empty
                    |> CommandCompletion.updateQuery "" [ choice "new"; choice "sessions"; choice "settings" ]
                    |> CommandCompletion.select 1

                Expect.equal
                    (CommandCompletion.selected moved |> Option.map _.name)
                    (Some "sessions")
                    "Down selects Sessions"

                let reordered =
                    moved
                    |> CommandCompletion.updateQuery "" [ choice "settings"; choice "new"; choice "sessions" ]

                Expect.equal
                    (CommandCompletion.selected reordered |> Option.map _.name)
                    (Some "sessions")
                    "reorder retains selection"

                let removed =
                    reordered
                    |> CommandCompletion.updateQuery "" [ choice "settings"; choice "new" ]

                Expect.equal
                    (CommandCompletion.selected removed |> Option.map _.name)
                    (Some "new")
                    "removed choice resets to the alphabetically first item"
            testCase "completion finds actions by name and description"
            <| fun _ ->
                let choices =
                    [
                        {
                            name = "New session"
                            description = "Open a conversation"
                            disabledReason = None
                            action = ClientAction.NewSession ""
                        }
                    ]

                for query in [ "SESSION"; "new"; "conversation" ] do
                    let completion =
                        CommandCompletion.empty |> CommandCompletion.updateQuery query choices

                    Expect.equal (CommandCompletion.selected completion |> Option.map _.name) (Some "New session") query

            testCase "new conversations have one command with an explicit purpose"
            <| fun _ ->
                let commands =
                    CommandRegistry.registry
                    |> List.filter (fun entry ->
                        match entry.action with
                        | ClientAction.NewSession _ -> true
                        | _ -> false)

                Expect.equal commands.Length 1 "one action in the menu"
                Expect.equal commands.Head.name "clear" "one command name"
                Expect.equal commands.Head.purpose "Start a new chat" "the purpose names the action"

            testCase "slash is a filtered command registry and Ctrl+P owns contextual actions"
            <| fun _ ->
                let state =
                    { ClientState.create (Path.GetTempPath()) "main" with
                        connection = ConnectionState.Disconnected
                    }

                let slash, _ =
                    ClientTransition.update 0L (ClientEvent.Act(ClientAction.TypeComposerText "/")) state

                let omni, _ =
                    ClientTransition.update 0L (ClientEvent.Act ClientAction.ToggleOmniPalette) state

                let slashNames =
                    CommandRegistry.slash slash
                    |> Option.get
                    |> CommandCompletion.matches
                    |> List.map _.name

                let expected =
                    CommandRegistry.registry
                    |> List.filter (fun command -> (CommandRegistry.reason slash command.action).IsNone)
                    |> List.map _.name
                    |> List.sortWith (fun a b -> System.StringComparer.OrdinalIgnoreCase.Compare(a, b))

                Expect.equal slashNames expected "slash only includes applicable commands, alphabetically"

                let omniNames =
                    OmniPalette.completion omni.interaction.omniPalette.Value omni
                    |> CommandCompletion.matches
                    |> List.map _.name

                Expect.equal omniNames.Head "Reconnect" "urgent recovery precedes alphabetic browsing"
                Expect.isFalse (List.contains "Reconnect" slashNames) "recovery is exclusive to omni"

            testCase "Help lists the keys to press in each area"
            <| fun _ ->
                let groups = ComposerTray.shortcutEntries

                Expect.equal
                    (groups |> List.map fst)
                    [ "Commands & modes"; "Navigation"; "Editing"; "Reading & stage" ]
                    "each area has a heading"

                for heading, entries in groups do
                    Expect.isNonEmpty entries heading
                    let labels = entries |> List.map fst
                    Expect.hasLength (List.distinct labels) labels.Length $"unique key labels in {heading}"

                    Expect.all
                        entries
                        (fun (key, label) -> not (String.IsNullOrWhiteSpace key || String.IsNullOrWhiteSpace label))
                        heading

                let labels = groups |> List.collect snd |> List.map fst

                let chords =
                    labels
                    |> List.collect (fun label -> label.Replace(" (empty)", "").Split(" / ") |> Array.toList)
                    |> Set.ofList

                for action in ClientKeys.actions do
                    for key in ClientKeys.keysFor action.id do
                        Expect.contains chords key action.label

                let esc = ClientKeys.keysFor KeyActionId.PanelDismiss |> List.exactlyOne

                for label in
                    [
                        "/"
                        "!"
                        "@"
                        "?"
                        $"{esc} {esc}"
                        "Alt+B / Alt+F"
                        "Ctrl+Home / Ctrl+End"
                        "m / c / r"
                    ] do
                    Expect.contains labels label "extra shortcuts and sequences are listed"

                let reading = groups |> List.last |> snd |> List.map fst
                Expect.contains reading "End" "the latest-message key is listed in Reading"
                Expect.contains reading "Enter" "the detail key is listed in Reading"
        ]

let private editorSuspendTest =
    testCaseTask "external editing preserves live updates and the draft when the edit fails"
    <| fun () ->
        Fixtures.withDirectory "galatea-external-editor-" (fun root ->
            task {
                use peer = new ClientConnectionFixture()
                use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                let token = lifetime.Token
                let presentation = TestPresentation()

                let requests =
                    Channel.CreateUnbounded<(string * string) * TaskCompletionSource<Result<string, string>>>()

                let edit draft (cancellation: CancellationToken) =
                    let result =
                        TaskCompletionSource<Result<string, string>>(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        )

                    requests.Writer.TryWrite(draft, result) |> ignore
                    result.Task.WaitAsync cancellation

                let running =
                    TerminalClient.runWithEffects
                        (Some edit)
                        None
                        presentation.Device
                        presentation.Attachments
                        (fun _ -> Ok())
                        root
                        "main"
                        peer.Connection
                        token

                let wait text = presentation.WaitFor(text, token)
                let notify notification = peer.Notify(notification, token)

                do!
                    withAsyncCleanup
                        (fun () ->
                            task {
                                do! presentation.WaitForFocusedRegion("composer", token)
                                let initial = QueryResponseFixtures.snapshot "main"

                                let initial =
                                    { initial with
                                        workspace = WorkspaceSnapshot.Dir(root, SnapshotAccess.ReadWrite)
                                    }

                                do!
                                    notify (
                                        ServerFrame.Event(
                                            HostEvent.Host
                                                {
                                                    instance = initial.instance

                                                }
                                        )
                                    )

                                do! notify (ServerFrame.Event(HostEvent.Session initial))

                                let command =
                                    "!while [ ! -f release ]; do sleep 0.02; done; printf 'completed while editing'; : > finished"

                                presentation.Push command
                                do! presentation.WaitForEditorCursor(command.Length - 1, token)
                                presentation.Push "\r"
                                do! presentation.WaitForEditorCursor(0, token)
                                presentation.Push "echo initial"
                                do! presentation.WaitForEditorCursor(12, token)
                                presentation.Push "\u0007"
                                let! draft, result = requests.Reader.ReadAsync token
                                Expect.equal draft ("echo initial", ".sh") "Ctrl+G opens the shell draft"

                                Expect.isFalse
                                    presentation.App.Value.Running
                                    "terminal run stopped before launching the editor"

                                File.WriteAllText(Path.Combine(root, "release"), "")

                                do!
                                    Fixtures.eventually 4. "shell completes while suspended" (fun () ->
                                        File.Exists(Path.Combine(root, "finished")))

                                do!
                                    notify (
                                        ServerFrame.Event(
                                            HostEvent.Session
                                                { initial with
                                                    title = Some "Live update"
                                                }
                                        )
                                    )

                                do!
                                    notify (
                                        ServerFrame.Event(
                                            HostEvent.Message(
                                                HistoryResponseFixtures.user "main" "one" None 1L "first queued event"
                                            )
                                        )
                                    )

                                do!
                                    notify (
                                        ServerFrame.Event(
                                            HostEvent.Message(
                                                HistoryResponseFixtures.user
                                                    "main"
                                                    "two"
                                                    (Some "one")
                                                    2L
                                                    "second queued event"
                                            )
                                        )
                                    )

                                Expect.isFalse
                                    presentation.App.Value.Running
                                    "notifications do not resume the UI early"

                                result.SetResult(Ok "echo edited")
                                do! wait "echo edited"
                                do! wait "first queued event"
                                do! wait "second queued event"
                                do! wait "completed while editing"
                                presentation.Push "\u0010status\r"
                                do! wait "Live update"
                                presentation.Push "\u001b"
                                do! presentation.WaitForFocusedRegion("composer", token)

                                presentation.Push "\u0007"
                                let! _, oversized = requests.Reader.ReadAsync token
                                oversized.SetResult(Ok(String('x', int ClientLimits.maxMessageUtf8Bytes + 1)))
                                do! wait "exceeds the message byte limit"

                                Expect.equal
                                    (presentation.FocusedEditor |> Option.map fst)
                                    (Some "echo edited")
                                    "oversized text leaves the draft intact"

                                presentation.Push "\u001b"
                                do! presentation.WaitForAbsent("! Shell", token)
                                presentation.Push "/editor\r"
                                let! draft, failed = requests.Reader.ReadAsync token
                                Expect.equal draft ("", ".md") "/editor opens the chat draft"
                                failed.SetResult(Error "External editor exited with code 7. Draft unchanged.")
                                do! wait "exited with code 7"

                                Expect.equal
                                    (presentation.FocusedEditor |> Option.map fst)
                                    (Some "")
                                    "failure preserves the empty draft"
                            })
                        (fun () ->
                            task {
                                lifetime.Cancel()
                                do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                            })
            })

let private editorSocketBurstTest =
    testCaseTask "the shared socket drains 450 live deltas while the external editor owns the terminal"
    <| fun () ->
        Fixtures.withDirectory "galatea-edit-socket-" (fun root ->
            task {
                use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                let token = lifetime.Token
                use _claim = BackendDiscovery.claimSupervisor root |> Fixtures.ok
                let path = BackendDiscovery.prepareSocket root |> Fixtures.ok

                use listener =
                    new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                listener.Bind(UnixDomainSocketEndPoint path)
                File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                listener.Listen 1

                let attaching = SocketClientConnection.Attach(root, path, token)
                use! socket = listener.AcceptAsync token
                socket.SendBufferSize <- 8192
                use stream = new NetworkStream(socket)
                use reader = new StreamReader(stream, leaveOpen = true)

                use host = new ClientOutput(stream, ClientTransports.outputBytes, socket.Dispose)

                let notify = NotificationLine.encode >> host.Post

                let initial = QueryResponseFixtures.snapshot "main"

                let session =
                    { initial with
                        state = SessionRunState.Running
                        workspace = WorkspaceSnapshot.Dir(root, SnapshotAccess.ReadWrite)
                    }

                notify (
                    ServerFrame.Event(
                        HostEvent.Host
                            {
                                instance = session.instance

                            }
                    )
                )

                let! attached = attaching
                notify (ServerFrame.Event(HostEvent.Session session))

                let presentation = TestPresentation()
                let inner = presentation.Device
                let mutable inEditor = 0
                let mutable suspendedIo = 0
                let mutable activeReads = 0

                let recordIo () =
                    if Volatile.Read(&inEditor) = 1 then
                        Interlocked.Increment(&suspendedIo) |> ignore

                let device =
                    { new ITerminalDevice with
                        member _.Size = inner.Size
                        member _.Start() = inner.Start()
                        member _.Stop() = inner.Stop()

                        member _.Write(text, cancellation) =
                            recordIo ()
                            inner.Write(text, cancellation)

                        member _.Read cancellation =
                            task {
                                recordIo ()
                                Interlocked.Increment(&activeReads) |> ignore

                                try
                                    return! inner.Read cancellation
                                finally
                                    Interlocked.Decrement(&activeReads) |> ignore
                            }

                        [<CLIEvent>]
                        member _.Resized = inner.Resized

                      interface ITerminalEnvironment with
                          member _.Variable name =
                              if name = "TERM" then Some "xterm-ghostty" else None
                    }

                let editing =
                    TaskCompletionSource<_>(TaskCreationOptions.RunContinuationsAsynchronously)

                let result =
                    TaskCompletionSource<_>(TaskCreationOptions.RunContinuationsAsynchronously)

                let edit draft (cancellation: CancellationToken) =
                    task {
                        Volatile.Write(&inEditor, 1)
                        editing.SetResult draft

                        try
                            return! result.Task.WaitAsync cancellation
                        finally
                            Volatile.Write(&inEditor, 0)
                    }

                let running =
                    TerminalClient.runWithEffects
                        (Some edit)
                        None
                        device
                        presentation.Attachments
                        (fun _ -> Ok())
                        root
                        "main"
                        (Fixtures.ok attached)
                        token

                do!
                    withAsyncCleanup
                        (fun () ->
                            task {
                                do! presentation.WaitForFocusedRegion("composer", token)
                                presentation.Push "original draft"
                                do! presentation.WaitFor("original draft", token)
                                presentation.Push "\u0007"
                                let! draft = editing.Task.WaitAsync token
                                Expect.equal draft ("original draft", ".md") "the editor receives the current draft"

                                let app = presentation.App.Value
                                Expect.isFalse app.Running "the editor owns the terminal"
                                Expect.equal (Volatile.Read(&activeReads)) 0 "the old terminal reader has joined"
                                let output = presentation.Output

                                let chunk = String.replicate 512 "x"

                                for _ in 1..450 do
                                    notify (ServerFrame.Event(HostEvent.Delta("main", None, false, chunk)))

                                notify (ServerFrame.Event(HostEvent.Session { session with head = Some "new-head" }))

                                use burst = CancellationTokenSource.CreateLinkedTokenSource token
                                burst.CancelAfter(TimeSpan.FromSeconds 8.)
                                let mutable caughtUp = false

                                while not caughtUp do
                                    let! line = reader.ReadLineAsync burst.Token
                                    Expect.isNotNull line "the client socket stays open during the burst"

                                    match
                                        Protocol.decode ClientLimits.maxObjectUtf8Bytes (nonNull line) |> Fixtures.ok
                                    with
                                    | Request.ReadHistory(_,
                                                          {
                                                              view = HistoryReadView.Conversation _
                                                          }) -> caughtUp <- true
                                    | _ -> ()

                                let attention =
                                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                                app.Post(fun () ->
                                    app.NotifyAttention("galatea", "Bell during the edit", true)
                                    app.NotifyAttention("galatea", "Live notification during the edit", false)
                                    attention.SetResult())

                                do! attention.Task.WaitAsync burst.Token

                                Expect.isFalse
                                    host.Cancellation.IsCancellationRequested
                                    "the host did not evict the client"

                                Expect.isFalse app.Running "processing the burst does not resume the terminal"

                                Expect.equal presentation.Output output "no terminal bytes leak during suspension"

                                result.SetResult(Ok "edited draft")
                                do! presentation.WaitFor("edited draft", token)

                                do!
                                    Fixtures.eventually
                                        4.
                                        "the coalesced attention notification appears after resume"
                                        (fun () ->
                                            presentation.Output.Contains(
                                                "\u001b]9;Live notification during the edit\u0007",
                                                StringComparison.Ordinal
                                            ))

                                Expect.isTrue app.Running "the same client resumed and redrew the draft"

                                Expect.equal
                                    (Volatile.Read(&suspendedIo))
                                    0
                                    "no terminal I/O occurs while the editor runs"

                                Expect.isFalse
                                    host.Cancellation.IsCancellationRequested
                                    "the connection survives resume"
                            })
                        (fun () ->
                            task {
                                lifetime.Cancel()
                                do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                            })
            })

let private clipboardReadTest =
    testCaseTask "clipboard image helpers check signatures, reject overflow, and stage private files"
    <| fun () ->
        task {
            let bytes (value: string) = Encoding.ASCII.GetBytes value

            let cases =
                [
                    ".png", Convert.FromHexString "89504E470D0A1A0A"
                    ".jpg", Convert.FromHexString "FFD8FF"
                    ".gif", bytes "GIF89a"
                    ".gif", bytes "GIF87a"
                    ".webp", bytes "RIFF0000WEBP"
                ]

            let read formats payload =
                ClientClipboard.readImageWith
                    (fun limit overflow (helper, args) _ ->
                        Expect.equal helper "wl-paste" "Wayland helper"

                        if args = [ "--list-types" ] then
                            Expect.equal overflow "Clipboard metadata exceeds limit." "metadata diagnostic"
                            Task.FromResult(0, bytes formats, "")
                        else
                            Expect.equal
                                args
                                [ "--no-newline"; "--type"; "image/png" ]
                                "prefer a supported bitmap target"

                            Expect.equal limit ClientClipboard.maximumImageBytes "bounded binary output"
                            Expect.equal overflow "Clipboard image exceeds 20 MiB." "image diagnostic"
                            Task.FromResult(0, payload, ""))
                    ImageClipboard.Wayland
                    false
                    CancellationToken.None

            for extension, input in cases do
                match! read "text/plain\nimage/png\nimage/gif\n" input with
                | Ok(Some(path, label)) ->
                    try
                        Expect.equal (Path.GetExtension path) extension "content signature chooses extension"
                        Expect.stringEnds label extension "label uses detected extension"

                        Expect.equal
                            (File.GetUnixFileMode path)
                            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                            "0600"

                        Expect.equal
                            (File.GetUnixFileMode(Path.GetDirectoryName(path) |> nonNull))
                            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
                            "0700"

                        Expect.equal (File.ReadAllBytes path) input "the exact staged bytes"
                    finally
                        ClientClipboard.deleteStaged path

                    Expect.isFalse
                        (Directory.Exists(Path.GetDirectoryName path))
                        "removing the staging file also removes its private directory"
                | result -> failtestf "expected image attachment, got %O" result

            let! invalid = read "image/png" (bytes "not an image")
            Expect.isError invalid "non-image refused"

            let! oversized =
                read "image/png" (Array.zeroCreate (ClientClipboard.maximumImageBytes + 1))

            Expect.equal oversized (Error "Clipboard image exceeds 20 MiB.") "oversized data is refused"
        }

let private readSelection backend target (payload: string) =
    let executable, listArgs, readArgs =
        match backend with
        | ImageClipboard.Wayland -> "wl-paste", [ "--list-types" ], [ "--no-newline"; "--type"; target ]
        | ImageClipboard.X11 ->
            let args mime =
                [ "-selection"; "clipboard"; "-t"; mime; "-o" ]

            "xclip", args "TARGETS", args target
        | _ -> failtest "Expected a selection clipboard."

    ClientClipboard.readImageWith
        (fun limit overflow (helper, args) _ ->
            Expect.equal helper executable "selection helper"
            Expect.isLessThan limit ClientClipboard.maximumImageBytes "clipboard metadata is bounded"

            let output =
                if args = listArgs then
                    "TARGETS\r\n  " + target + "\t\rTIMESTAMP\n"
                else
                    Expect.equal args readArgs "request the offered target"
                    payload

            let bytes = Encoding.UTF8.GetBytes output

            if bytes.Length > limit then
                Task.FromException<_>(InvalidDataException overflow)
            else
                Task.FromResult(0, bytes, ""))
        backend
        false
        CancellationToken.None

let private readMac (output: string) =
    ClientClipboard.readImageWith
        (fun _ _ (executable, arguments) _ ->
            match executable, arguments with
            | "osascript", [ "-e"; script; _ ] ->
                Expect.stringContains script "«class furl»" "Finder file URL"
                Expect.stringContains script "«class utf8»" "plain text fallback"
                Task.FromResult(0, Encoding.UTF8.GetBytes output, "")
            | other -> failtestf "Expected osascript, got %O" other)
        ImageClipboard.MacOS
        false
        CancellationToken.None

let private readWindows code bytes diagnostics =
    ClientClipboard.readImageWith
        (fun limit _ (executable, arguments) _ ->
            Expect.equal limit (ClientClipboard.maximumImageBytes + 1) "image limit plus the format byte"

            match executable, arguments with
            | "powershell.exe", [ "-NoProfile"; "-NonInteractive"; "-STA"; "-Command"; script ] ->
                Expect.stringContains script "::GetImage()" "bitmap clipboard"
                Expect.stringContains script "::GetFileDropList()" "Explorer file drop"
                Expect.stringContains script "::GetText()" "plain text fallback"
                Task.FromResult(code, bytes, diagnostics)
            | other -> failtestf "Expected Windows clipboard helper, got %O" other)
        ImageClipboard.Wsl
        false
        CancellationToken.None

let private expectStaged (source: string) expectedExtension expected =
    function
    | Ok(Some(path, label)) ->
        try
            Expect.notEqual path source "paste uses a different path"
            Expect.equal (Path.GetExtension path) expectedExtension "signature determines the staging extension"
            Expect.stringEnds label expectedExtension "label uses the staging extension"
            Expect.equal (File.ReadAllBytes path) expected "staging preserves all bytes"

            Expect.equal
                (File.GetUnixFileMode path)
                (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                "only the owner can access the staged file"
        finally
            ClientClipboard.deleteStaged path

        Expect.isFalse (File.Exists path) "the staged copy is deleted"
        Expect.equal (File.ReadAllBytes source) expected "cleanup preserves the source bytes"
    | other -> failtestf "Expected a staged image, got %O" other

let private clipboardFileTests =
    [
        testCaseTask "Wayland and X11 paste one local URI or GNOME file-list entry"
        <| fun () ->
            Fixtures.withDirectory "galatea-copy-uri-" (fun root ->
                task {
                    let source = Path.Combine(root, "画像 with # space.PNG")
                    let contents = Convert.FromHexString "89504E470D0A1A0A0001"
                    File.WriteAllBytes(source, contents)
                    let uri = Uri(source).AbsoluteUri

                    for backend in [ ImageClipboard.Wayland; ImageClipboard.X11 ] do
                        let! direct =
                            readSelection backend "text/uri-list" ("# copied file\r\n" + uri + "\r\n")

                        expectStaged source ".png" contents direct

                        let! gnome = readSelection backend "x-special/gnome-copied-files" ("copy\n" + uri)
                        expectStaged source ".png" contents gnome

                        let! multiple = readSelection backend "text/uri-list" (uri + "\r\n" + uri)
                        Expect.equal multiple (Ok None) "an entire multi-file selection is declined"

                        let! remote = readSelection backend "text/uri-list" "file://server/path/image.png"
                        Expect.equal remote (Ok None) "remote file URI is ignored"
                })
        testCaseTask "Wayland and X11 ignore file selection metadata above 16 KiB"
        <| fun () ->
            task {
                let files = String.replicate 600 "file:///tmp/clipboard-image.png\r\n"
                Expect.isGreaterThan (Encoding.UTF8.GetByteCount files) 16384 "fixture exceeds the metadata limit"

                for backend in [ ImageClipboard.Wayland; ImageClipboard.X11 ] do
                    let! uris = readSelection backend "text/uri-list" files
                    Expect.equal uris (Ok None) "an oversized URI list is ignored"

                    let! gnome = readSelection backend "x-special/gnome-copied-files" ("copy\n" + files)
                    Expect.equal gnome (Ok None) "an oversized GNOME file list is ignored"
            }
        testCaseTask "WSL stages bitmap, file-drop bytes, and copied text paths"
        <| fun () ->
            Fixtures.withDirectory "galatea-copy-windows-" (fun root ->
                task {
                    let cases =
                        [
                            1uy, ".png", ".png", Convert.FromHexString "89504E470D0A1A0A"
                            2uy, ".jpeg", ".jpg", Convert.FromHexString "FFD8FF"
                            3uy, ".gif", ".gif", Encoding.ASCII.GetBytes "GIF89a"
                            4uy, ".webp", ".webp", Encoding.ASCII.GetBytes "RIFF0000WEBP"
                        ]

                    for format, extension, stagedExtension, contents in cases do
                        let source = Path.Combine(root, "copied" + extension)
                        File.WriteAllBytes(source, contents)

                        let! dropped = readWindows 0 (Array.append [| format |] contents) ""
                        expectStaged source stagedExtension contents dropped

                        let! text = readWindows 0 (Array.append [| 5uy |] (Encoding.UTF8.GetBytes source)) ""
                        expectStaged source stagedExtension contents text

                    let contents = File.ReadAllBytes(Path.Combine(root, "copied.png"))
                    let! bitmap = readWindows 0 (Array.append [| 0uy |] contents) ""
                    expectStaged (Path.Combine(root, "copied.png")) ".png" contents bitmap

                    let! empty = readWindows 0 [||] ""
                    Expect.equal empty (Ok None) "no bitmap, dropped file, or path"

                    let! mismatch = readWindows 0 (Array.append [| 2uy |] contents) ""

                    Expect.equal
                        mismatch
                        (Error "Clipboard image does not match its file extension.")
                        "extension is checked"

                    let! oversized = readWindows 1 [||] "Clipboard image exceeds 20 MiB."
                    Expect.isError oversized "Windows reports oversized file-drop data"
                })
        testCaseTask "macOS stages a Finder file URL and a quoted pathname"
        <| fun () ->
            Fixtures.withDirectory "galatea-copy-mac-" (fun root ->
                task {
                    let source = Path.Combine(root, "Finder image.jpeg")
                    let contents = Convert.FromHexString "FFD8FF"
                    File.WriteAllBytes(source, contents)

                    let! finder = readMac ("file\n" + source + "\n")
                    expectStaged source ".jpg" contents finder

                    let! text = readMac ("text\n  '" + source + "'  \n")
                    expectStaged source ".jpg" contents text

                    let! ordinary = readMac "text\nordinary text\n"
                    Expect.equal ordinary (Ok None) "ordinary text is ignored"
                })
        testCaseTask "plain-text paste accepts one image path and ignores ordinary text"
        <| fun () ->
            Fixtures.withDirectory "galatea-copy-path-" (fun root ->
                task {
                    let source = Path.Combine(root, "file with spaces.webp")
                    let contents = Encoding.ASCII.GetBytes "RIFF0000WEBP"
                    File.WriteAllBytes(source, contents)

                    for backend in [ ImageClipboard.Wayland; ImageClipboard.X11 ] do
                        for mime in [ "text/plain;charset=utf-8"; "text/plain; charset=utf-8"; "text/plain" ] do
                            for path in [ " " + source + " "; "'" + source + "'"; "\"" + source + "\"" ] do
                                let! staged = readSelection backend mime path
                                expectStaged source ".webp" contents staged

                            for text in [ "ordinary text"; source + "\n" + source; source + ".missing.webp" ] do
                                let! ignored = readSelection backend mime text
                                Expect.equal ignored (Ok None) "text without one existing image path is ignored"
                })
        testCaseTask "copied text cannot attach an image relative to the launch directory"
        <| fun () ->
            task {
                let name = Path.GetRandomFileName() + ".png"
                let cwd = Directory.GetCurrentDirectory()
                let source = Path.Combine(cwd, name)

                do
                    use image = new FileStream(source, FileMode.CreateNew)
                    let signature = Convert.FromHexString "89504E470D0A1A0A"
                    image.Write(signature, 0, signature.Length)

                let check =
                    function
                    | Ok(Some(path, _)) ->
                        ClientClipboard.deleteStaged path
                        failtest "A copied path must name an absolute local file."
                    | result -> Expect.equal result (Ok None) "a non-local or relative path is ignored"

                try
                    for path in [ name; "../" + Path.GetFileName cwd + "/" + name; "/" + source ] do
                        for backend in [ ImageClipboard.Wayland; ImageClipboard.X11 ] do
                            let! result = readSelection backend "text/plain" path
                            check result

                        let! mac = readMac ("text\n" + path + "\n")
                        check mac
                finally
                    File.Delete source
            }
        testCaseTask "local image paste rejects oversize, wrong extensions, and invalid signatures"
        <| fun () ->
            Fixtures.withDirectory "galatea-copy-invalid-" (fun root ->
                task {
                    let oversized = Path.Combine(root, "large.png")

                    do
                        use file = File.Create oversized
                        file.SetLength(int64 ClientClipboard.maximumImageBytes + 1L)

                    let mismatch = Path.Combine(root, "wrong.png")
                    File.WriteAllText(mismatch, "GIF89a")
                    let invalid = Path.Combine(root, "invalid.gif")
                    File.WriteAllText(invalid, "text")

                    for path, expected in
                        [
                            oversized, "Clipboard image exceeds 20 MiB."
                            mismatch, "Clipboard image does not match its file extension."
                            invalid, "Clipboard data does not have a PNG, JPEG, GIF, or WebP signature."
                        ] do
                        let! uri =
                            readSelection ImageClipboard.Wayland "text/uri-list" (Uri(path).AbsoluteUri)

                        Expect.equal uri (Error expected) "file URI validates the selected file"
                        let! plain = readSelection ImageClipboard.X11 "text/plain" path
                        Expect.equal plain (Error expected) "copied pathname validates the selected file"
                        let! finder = readMac ("file\n" + path + "\n")
                        Expect.equal finder (Error expected) "Finder file URL validates the selected file"
                        Expect.isTrue (File.Exists path) "rejection preserves the source"
                })
    ]

let private clipboardOverflowTest =
    testCaseTask "image and metadata overflow stop a helper with open output pipes"
    <| fun () ->
        task {
            for metadata in [ false; true ] do
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 4.)
                let elapsed = Stopwatch.StartNew()

                let! result =
                    ClientClipboard.readImageWith
                        (fun limit message (_, arguments) token ->
                            if not metadata && arguments = [ "--list-types" ] then
                                Task.FromResult(0, Encoding.UTF8.GetBytes "image/png", "")
                            else
                                let command = $"head -c %d{limit + 1} /dev/zero; exec sleep 30"
                                ClientClipboard.runImageHelper limit message ("/bin/sh", [ "-c"; command ]) token)
                        ImageClipboard.Wayland
                        false
                        deadline.Token

                let expected =
                    if metadata then
                        "Clipboard metadata exceeds limit."
                    else
                        "Clipboard image exceeds 20 MiB."

                Expect.equal result (Error expected) "the overflow diagnostic describes the failing stream"

                Expect.isLessThan
                    elapsed.Elapsed
                    (TimeSpan.FromSeconds 4.)
                    "does not wait for stderr or the helper deadline"
        }

let private clipboardEnvironmentTest =
    testCaseTask "Wayland start failure falls back to X11 and staging handles doubled temp separators"
    <| fun () ->
        Fixtures.withDirectory "galatea-clipboard-env-" (fun root ->
            task {
                let helper = Path.Combine(root, "xclip")

                File.WriteAllText(
                    helper,
                    "#!/bin/sh\ncase \"$4\" in TARGETS) printf 'image/gif\\n';; image/gif) printf 'GIF89a';; *) exit 1;; esac\n"
                )

                File.SetUnixFileMode(helper, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                let environment =
                    [
                        "PATH", root
                        "TMPDIR", root + "//"
                        "WAYLAND_DISPLAY", "fixture"
                        "DISPLAY", ":42"
                        "WSL_DISTRO_NAME", ""
                        "WSL_INTEROP", ""
                    ]

                let before =
                    environment
                    |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)

                try
                    for name, value in environment do
                        Environment.SetEnvironmentVariable(name, value)

                    let read () =
                        if OperatingSystem.IsMacOS() then
                            ClientClipboard.readImageWith
                                ClientClipboard.runImageHelper
                                ImageClipboard.Wayland
                                true
                                CancellationToken.None
                        else
                            ClientClipboard.readImage CancellationToken.None

                    for externallyRemoved in [ false; true ] do
                        match! read () with
                        | Ok(Some(path, _)) ->
                            let parent = Path.GetDirectoryName path |> nonNull
                            Expect.equal (File.ReadAllText path) "GIF89a" "X11 supplied the image"

                            if externallyRemoved then
                                Directory.Delete(parent, true)

                            ClientClipboard.deleteStaged path
                            Expect.isFalse (Directory.Exists parent) "the staging directory is gone"
                        | other -> failtestf "Expected an X11 clipboard image, got %O" other
                finally
                    for name, value in before do
                        Environment.SetEnvironmentVariable(name, value)
            })

let private editorDispatchTest =
    testCaseTask "UiApp dispatches callbacks in order during terminal suspension"
    <| fun () ->
        task {
            use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
            let token = lifetime.Token
            let device = TestTerminalDevice(24, 3)
            let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))

            let editing =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let resume =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let finished =
                TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

            let mutable called = 0
            let running = app.RunAsync token

            do!
                withAsyncCleanup
                    (fun () ->
                        task {
                            app.Post(fun () ->
                                app.Suspend(fun cancellation ->
                                    task {
                                        editing.SetResult()
                                        do! resume.Task.WaitAsync cancellation
                                        return fun () -> finished.SetResult called
                                    })
                                |> ignore)

                            do! editing.Task.WaitAsync token
                            Expect.isFalse app.Running "loop is suspended"

                            let drained =
                                TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

                            for index in 1..450 do
                                let! admitted =
                                    app.PostAsync(
                                        (fun () ->
                                            Expect.equal index (called + 1) "callbacks run in posting order"
                                            called <- index),
                                        token
                                    )

                                Expect.isTrue admitted "the callback was admitted"

                            do! app.PostAsync((fun () -> drained.SetResult called), token) :> Task
                            let! suspendedCount = drained.Task.WaitAsync token
                            Expect.equal suspendedCount 450 "callback capacity is released while the editor runs"
                            resume.SetResult()
                            let! replayed = finished.Task.WaitAsync token
                            Expect.equal replayed 450 "the editor result sees all preceding callbacks"
                        })
                    (fun () ->
                        task {
                            app.Stop()
                            do! running
                        })
        }

let private pendingImagesTest =
    testCaseTask "clipboard pills support keyboard removal, refused image-only send, acceptance, and exit cleanup"
    <| fun () ->
        Fixtures.withDirectory "galatea-clipboard-draft-" (fun root ->
            task {
                use peer = new ClientConnectionFixture()
                use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                let token = lifetime.Token
                let presentation = TestPresentation()
                let mutable index = 0

                let path n =
                    Path.Combine(root, sprintf "clip-%d.png" n)

                let read _ =
                    let n = Interlocked.Increment(&index)
                    File.WriteAllBytes(path n, Convert.FromHexString "89504E470D0A1A0A")
                    Task.FromResult(Ok(Some(path n, Path.GetFileName(path n))))

                let running =
                    TerminalClient.runWithEffects
                        None
                        (Some read)
                        presentation.Device
                        presentation.Attachments
                        (fun _ -> Ok())
                        root
                        "main"
                        peer.Connection
                        token

                let nextMessage () =
                    task {
                        let! request =
                            expectRequest peer peer presentation token "image-only message" (function
                                | Request.Message _ -> true
                                | _ -> false)

                        match request with
                        | Request.Message message -> return message
                        | _ -> return failtest "expected a message"
                    }

                do!
                    withAsyncCleanup
                        (fun () ->
                            task {
                                do! presentation.WaitForFocusedRegion("composer", token)
                                presentation.Push "\u0016"
                                do! presentation.WaitFor("Image: clip-1.png", token)
                                presentation.Push "\u007f"
                                do! presentation.WaitForAbsent("Image: clip-1.png", token)
                                Expect.isFalse (File.Exists(path 1)) "removing the pill deletes the staged file"
                                presentation.Push "/paste\r"
                                do! presentation.WaitFor("Image: clip-2.png", token)
                                presentation.Push "\r"
                                let! message = nextMessage ()
                                Expect.equal message.text "" "empty text is valid with an image"
                                Expect.equal message.attachments [ path 2 ] "protocol carries the staged image path"
                                Expect.isTrue (File.Exists(path 2)) "still present while admission waits"
                                do! presentation.WaitForAbsent("Image: clip-2.png", token)

                                do!
                                    peer.Notify(
                                        ServerFrame.Problem
                                            {
                                                owner = ProblemOwner.Request message.id
                                                code = ProblemCode.Refused
                                                text = "Please retry"
                                            },
                                        token
                                    )

                                do! presentation.WaitFor("Image: clip-2.png", token)
                                Expect.isTrue (File.Exists(path 2)) "refused admission restores the attachment"
                                presentation.Push "\r"
                                let! retry = nextMessage ()

                                Expect.equal
                                    retry.attachments
                                    message.attachments
                                    "retry references the original staged file"

                                do!
                                    peer.Notify(
                                        ServerFrame.Reply(
                                            HostReply.Accepted(
                                                AdmissionKind.Message,
                                                retry.id,
                                                (SessionTarget.ofSelector (Message.selector retry).Value),
                                                "image-input",
                                                1L
                                            )
                                        ),
                                        token
                                    )

                                do!
                                    Fixtures.eventually 4. "admitted staging file is gone" (fun () ->
                                        not (File.Exists(path 2)))

                                presentation.Push "\u0016"
                                do! presentation.WaitFor("Image: clip-3.png", token)
                                Expect.isTrue (File.Exists(path 3)) "draft owns the remaining image"

                                do!
                                    peer.Notify(
                                        ServerFrame.Event(
                                            HostEvent.SessionRemoved(
                                                SessionTarget.ofSelector (Message.selector retry).Value
                                            )
                                        ),
                                        token
                                    )

                                do! presentation.WaitForAbsent("Image: clip-3.png", token)

                                Expect.isFalse
                                    (File.Exists(path 3))
                                    "deletion releases the file while the client is open"

                                presentation.Push "\u0016"
                                do! presentation.WaitFor("Image: clip-4.png", token)
                            })
                        (fun () ->
                            task {
                                lifetime.Cancel()
                                do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                            })

                Expect.isFalse (File.Exists(path 4)) "client exit deletes unused staging files"
            })

let private committedFrameTests =
    testList
        "committed frames/unit"
        [
            testCaseTask "the first frame shows theme previews, saved switches and OSC 11 reports without a stage"
            <| fun () ->
                task {
                    use peer = new ClientConnectionFixture()
                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                    let presentation = TestPresentation(width = 120, background = (18uy, 20uy, 26uy))
                    let root = Directory.CreateTempSubdirectory("galatea-theme-frame-")
                    let path = Path.Combine(root.FullName, "tui.json")

                    let preferences =
                        { ClientPreferences.defaults with
                            theme = ClientTheme.Light
                            companion =
                                { Galatea.Avatar.CompanionOptions.defaults with
                                    Mode = Galatea.Avatar.CompanionMode.Off
                                }
                        }

                    let resolve theme background =
                        let capabilities = presentation.App.Value.Capabilities

                        TerminalTheme.resolve
                            theme
                            { capabilities with
                                Background = background
                            }

                    let color =
                        function
                        | Rgb(r, g, b) -> Nullable(TestColor.FromRgb(r, g, b))
                        | Default -> Nullable()
                        | Indexed index -> failtestf "Expected truecolor, got palette index %d" index

                    let background (frame: TestFrame) = frame.Cell(0, 0).Value.Background

                    let accent (frame: TestFrame) =
                        let x, y = frame.FindText("◇ Galatea").Value
                        frame.Cell(x, y).Value.Foreground

                    Expect.equal (ClientPreferences.save path preferences) (Ok()) "write the initial theme"

                    let running =
                        TerminalClient.runWithPreferences
                            presentation.Device
                            presentation.Attachments
                            (fun _ -> Ok())
                            (Some path)
                            ""
                            "main"
                            peer.Connection
                            stop.Token

                    do!
                        Galatea.TestSupport.withAsyncCleanup
                            (fun () ->
                                task {
                                    let screen text =
                                        presentation.WaitForFrame(
                                            text,
                                            (fun frame -> if frame.ScreenContains text then Some frame else None),
                                            stop.Token
                                        )

                                    let! light = screen "◇ Galatea"

                                    Expect.equal
                                        (background light)
                                        (color (resolve ClientTheme.Light None).Background)
                                        "initial theme"

                                    let choice label =
                                        presentation.WaitForFrame(
                                            $"theme choice {label}",
                                            (fun frame ->
                                                if frame.FocusedListItem = Some label then
                                                    Some frame
                                                else
                                                    None),
                                            stop.Token
                                        )

                                    presentation.Push "/theme\r"
                                    let! _ = choice "Light"
                                    presentation.Push "\u001b[A"
                                    let! preview = choice "Dark"

                                    Expect.equal
                                        (background preview)
                                        (color (resolve ClientTheme.Dark None).Background)
                                        "first preview frame"

                                    presentation.Push "\u001b"
                                    do! presentation.WaitForFocusedRegion("composer", stop.Token)
                                    presentation.Push "/theme auto\r"
                                    let! saved = screen "Theme set to Auto."

                                    Expect.equal
                                        (background saved)
                                        (color Default)
                                        "first frame after switching to Auto"

                                    let reported = (240uy, 240uy, 240uy)

                                    let next =
                                        presentation.WaitForFrame(
                                            "first frame after OSC 11",
                                            (fun frame ->
                                                let capabilities = presentation.App.Value.Capabilities

                                                if
                                                    frame.CompositionSequence > saved.CompositionSequence
                                                    && capabilities.Background = Some reported
                                                then
                                                    Some frame
                                                else
                                                    None),
                                            stop.Token
                                        )

                                    presentation.Push "\u001b]11;rgb:f0f0/f0f0/f0f0\u001b\\"
                                    let! updated = next
                                    let expected = resolve ClientTheme.Auto (Some reported)

                                    Expect.notEqual
                                        (accent saved)
                                        (color expected.Accent)
                                        "the report changes the accent"

                                    Expect.equal
                                        (accent updated)
                                        (color expected.Accent)
                                        "the first frame uses the reported background"
                                })
                            (fun () ->
                                task {
                                    stop.Cancel()

                                    try
                                        do! running
                                    finally
                                        root.Delete true
                                })
                }

            testCaseTask "focus, text and clicks wait for commit on both sides of the device write"
            <| fun () ->
                task {
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let token = deadline.Token

                    let before =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let after = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                    use applyBytes = new ManualResetEventSlim()
                    use finishWrite = new ManualResetEventSlim()

                    let mutable writeGate = 0

                    let pause
                        fromPhase
                        toPhase
                        (reached: TaskCompletionSource)
                        (release: ManualResetEventSlim)
                        _
                        (cancellation: CancellationToken)
                        =
                        if Interlocked.CompareExchange(&writeGate, toPhase, fromPhase) = fromPhase then
                            reached.SetResult()
                            release.Wait cancellation

                    let terminal =
                        TestPresentation(
                            40,
                            8,
                            beforeWrite = pause 1 2 before applyBytes,
                            afterWrite = pause 2 3 after finishWrite
                        )

                    let reach description (signal: Task) =
                        task {
                            let! reached = TestWait.ForTask(signal, TimeSpan.FromSeconds 3.)
                            Expect.isTrue reached description
                        }

                    let raw = terminal.Device :?> TestTerminalDevice

                    let clicked =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let mutable picker = true

                    let view () =
                        let content =
                            Ui.vertical
                                [
                                    Ui.text (if picker then "Waiting" else "Composer ready")
                                    Ui.button "Compose" ignore |> Ui.key "composer" |> Ui.region "composer"
                                    if not picker then
                                        Ui.text "Working directory"
                                    Ui.button "Choose folder" (fun () -> clicked.SetResult()) |> Ui.key "folder"
                                ]

                        Ui.layers
                            [
                                Ui.layer content
                                if picker then
                                    Ui.scrimModal
                                        None
                                        (Ui.button "Folder picker" ignore |> Ui.key "picker" |> Ui.fixedWidth 20)
                            ]
                        |> Ui.bind (fun bindings ->
                            bindings.Bind(
                                "Esc",
                                fun () ->
                                    picker <- false
                                    Volatile.Write(&writeGate, 1)
                            ))

                    let app, running = startView terminal view token

                    do!
                        withAsyncCleanup
                            (fun () ->
                                task {
                                    do! terminal.WaitForFocusedMetric("picker", token)
                                    terminal.Push "\u001b"
                                    do! reach "writer reached the gate before applying bytes" before.Task
                                    Expect.equal app.FocusedKey "composer" "live focus follows the dismissal"

                                    Expect.isFalse
                                        (raw.Contains "Composer ready")
                                        "the device still shows the previous frame"

                                    let focused = terminal.WaitForFocusedMetric("composer", token)
                                    let shown = terminal.WaitFor("Composer ready", token)
                                    let absent = terminal.WaitForAbsent("[Folder picker]", token)

                                    let composerShown (frame: TestFrame) =
                                        frame.ScreenContains "Composer ready" && frame.FocusedRegion = Some "composer"

                                    let click = terminal.ClickControl("folder", token, whenFrame = composerShown)

                                    let pending () =
                                        Expect.isFalse focused.IsCompleted "focus wait is pending"
                                        Expect.isFalse shown.IsCompleted "text wait is pending"
                                        Expect.isFalse absent.IsCompleted "absence wait is pending"
                                        Expect.isFalse click.IsCompleted "click is pending"
                                        Expect.isFalse clicked.Task.IsCompleted "input has not reached either layout"

                                    pending ()
                                    applyBytes.Set()
                                    do! reach "writer reached the gate after applying bytes" after.Task

                                    Expect.isTrue
                                        (raw.Contains "Composer ready")
                                        "the writer has changed the virtual screen"

                                    let changed =
                                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                    app.Post(fun () ->
                                        app.Focus "folder"
                                        changed.SetResult())

                                    do! changed.Task.WaitAsync token

                                    Expect.equal
                                        app.FocusedKey
                                        "folder"
                                        "live focus advances while the write is blocked"

                                    Expect.isTrue
                                        (terminal.ScreenContains "[Folder picker]")
                                        "the published screen stays on the picker"

                                    pending ()

                                    let composition sequence =
                                        terminal.WaitForFrame(
                                            $"composition {sequence}",
                                            (fun frame ->
                                                if frame.CompositionSequence = sequence then
                                                    Some frame
                                                else
                                                    None),
                                            token
                                        )

                                    let sequence = app.CompositionSequence
                                    let afterBytes = composition sequence
                                    let folder = composition (sequence + 1L)

                                    Expect.isFalse
                                        afterBytes.IsCompleted
                                        "a new wait also sees the committed picker screen"

                                    finishWrite.Set()
                                    let! first = afterBytes

                                    Expect.equal
                                        (first.FocusedNode |> Option.map _.MetricName)
                                        (Some "composer")
                                        "focus at composition"

                                    let! next = folder

                                    Expect.equal
                                        (next.FocusedNode |> Option.map _.MetricName)
                                        (Some "folder")
                                        "the next composition shows folder focus"

                                    do! focused
                                    do! shown
                                    do! absent
                                    do! click
                                    do! reach "click reached the newly committed folder control" clicked.Task
                                })
                            (fun () -> stopView app running)
                }

            testCaseTask "ClickControl waits for an overlapping button to uncover its target"
            <| fun () ->
                task {
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let token = deadline.Token
                    let terminal = TestPresentation()
                    let mutable covered = true

                    let activated =
                        TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let button key =
                        Ui.button key (fun () -> activated.TrySetResult key |> ignore) |> Ui.key key

                    let view () =
                        Ui.layers
                            [
                                Ui.layer (button "lower")
                                if covered then
                                    Ui.layer (button "upper")
                            ]

                    let app, running = startView terminal view token

                    do!
                        withAsyncCleanup
                            (fun () ->
                                task {
                                    do! terminal.WaitFor("[upper]", token)
                                    let click = terminal.ClickControl("lower", token)
                                    Expect.isFalse click.IsCompleted "the covered button has no clickable cell"
                                    app.Post(fun () -> covered <- false)
                                    do! click
                                    let! key = activated.Task.WaitAsync token
                                    Expect.equal key "lower" "only the uncovered target receives the click"
                                })
                            (fun () -> stopView app running)
                }

            testCaseTask "a metadata-only commit publishes a new observation without terminal bytes"
            <| fun () ->
                task {
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let token = deadline.Token
                    let terminal = TestPresentation()
                    let absent = terminal.WaitForAbsent("never shown", token)
                    Expect.isFalse absent.IsCompleted "absence requires a first committed frame"
                    let mutable key = "first"

                    let completed =
                        TaskCompletionSource<UiFrameTiming>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let frameCompleted =
                        fun timing ->
                            if timing.OutputCharacters = 0 then
                                completed.TrySetResult timing |> ignore

                    let app =
                        UiApp(
                            terminal.Device,
                            (fun () -> UiFrame.Plain(Ui.text "中 same cells" |> Ui.key key)),
                            frameCommitted = terminal.CommitFrame,
                            frameCompleted = frameCompleted
                        )

                    terminal.Attach app
                    let running = app.RunAsync token

                    do!
                        withAsyncCleanup
                            (fun () ->
                                task {
                                    do! absent
                                    let before = terminal.Frame.Value
                                    let leading = { X = 0; Y = 0; Width = 1; Height = 1 }

                                    Expect.isNone
                                        (before.FindText("中", within = leading))
                                        "a clipped wide glyph cannot match"

                                    Expect.equal
                                        (before.FindText("中", within = { leading with Width = 2 }))
                                        (Some(0, 0))
                                        "the complete glyph matches"

                                    let output = terminal.Output
                                    Expect.isSome (before.Bounds "first") "initial metadata is published"
                                    let! after = terminal.PostAndWaitForFrame((fun () -> key <- "second"), token)
                                    let! timing = completed.Task.WaitAsync token
                                    Expect.equal after.Timing timing "both callbacks observe the same commit"
                                    Expect.equal timing.OutputCharacters 0 "the commit has no output diff"
                                    Expect.equal terminal.Output output "the device received no new bytes"
                                    Expect.equal after.Screen before.Screen "the cells stay the same"
                                    Expect.isSome (after.Bounds "second") "new layout metadata is published"
                                    Expect.isNone (after.Bounds "first") "the old key has disappeared"
                                    Expect.isSome (before.Bounds "first") "the earlier observation stays immutable"
                                })
                            (fun () -> stopView app running)
                }
        ]

let tests =
    testList
        "terminal interaction"
        [
            committedFrameTests
            completionTests
            testList "clipboard image/unit" ([ clipboardReadTest; editorDispatchTest ] @ clipboardFileTests)
            testList
                "editor and images/integration"
                [
                    editorSuspendTest
                    editorSocketBurstTest
                    pendingImagesTest
                    clipboardOverflowTest
                    testSequenced clipboardEnvironmentTest
                ]
            testList
                "integration"
                [
                    testCase "attention protocol selection and escaping"
                    <| fun () ->
                        let select overrides name =
                            TerminalCapabilities.notificationProtocol ((Map.ofList overrides).TryFind) name

                        for overrides, name, expected in
                            [
                                [ "TMUX", "1"; "TERM_PROGRAM", "ghostty" ], "", NotificationProtocol.Bell
                                [ "TERM", "screen-256color"; "KITTY_WINDOW_ID", "2" ], "", NotificationProtocol.Bell
                                [ "TERM", "tmux-256color" ], "kitty", NotificationProtocol.Bell
                                [ "TERM", "xterm-kitty" ], "", NotificationProtocol.Osc99
                                [], "kitty 0.40", NotificationProtocol.Osc99
                                [ "TERM_PROGRAM", "ghostty" ], "", NotificationProtocol.Osc9
                                [ "TERM_PROGRAM", "iTerm.app" ], "", NotificationProtocol.Osc9
                                [ "TERM_PROGRAM", "WezTerm" ], "", NotificationProtocol.Osc9
                                [ "TERM", "foot" ], "", NotificationProtocol.Osc99
                                [ "TERM", "foot-extra" ], "", NotificationProtocol.Osc99
                                [ "WT_SESSION", "1" ], "", NotificationProtocol.Bell
                                [], "unknown", NotificationProtocol.Bell
                            ] do
                            Expect.equal (select overrides name) expected (sprintf "%O %s" overrides name)

                        let unsafeText = "  test  \u001b\u0007\u009c\u007f  text " + String('a', 150)

                        let control =
                            TerminalCapabilities.formatNotification "galatea" NotificationProtocol.Osc9 unsafeText

                        Expect.stringStarts control "\u001b]9;test text " "controls are stripped and spaces collapse"
                        Expect.equal control.Length 125 "payload contains at most 120 UTF-16 code units"

                        Expect.equal
                            (TerminalCapabilities.formatNotification "galatea" NotificationProtocol.Osc99 "plain")
                            "\u001b]99;i=galatea:d=1;plain\u001b\\"
                            "Kitty displays the completed notification"

                        Expect.equal
                            (TerminalCapabilities.formatNotification "custom-editor" NotificationProtocol.Osc99 "plain")
                            "\u001b]99;i=custom-editor:d=1;plain\u001b\\"
                            "the caller supplies the application identity"

                        let format =
                            TerminalCapabilities.formatNotification "galatea" NotificationProtocol.Osc9

                        let frame value = "\u001b]9;" + value + "\u0007"
                        let prefix = String('a', 119)

                        for input, expected in
                            [
                                "4;1;50", frame "4:1:50"
                                "Build\nfinished\tnow\rready", frame "Build finished now ready"
                                prefix + " b", frame prefix
                                prefix + "😀", frame prefix
                                "a" + String([| char 0xD800; 'b'; char 0xDC00 |]) + "😀", frame "ab😀"
                                "", "\u0007"
                                "\u001b\u0007\n\t", "\u0007"
                            ] do
                            Expect.equal (format input) expected "frame contains a bounded and sanitized message"

                    testCaseTask "terminal focus input and coalesced attention use the single writer"
                    <| fun () ->
                        task {
                            let terminal = TestTerminalDevice(70, 20)

                            let mutable activity = 0

                            let lost =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let gained =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let focusChanged =
                                fun focused -> (if focused then gained else lost).TrySetResult() |> ignore

                            let userActivity = fun () -> Interlocked.Increment(&activity) |> ignore

                            let ui =
                                UiApp(
                                    terminal,
                                    (fun () -> UiFrame.Plain(((fun () -> Ui.button "Ready" ignore)) ())),
                                    environment = (fun name -> if name = "TERM_PROGRAM" then Some "ghostty" else None),
                                    focusChanged = focusChanged,
                                    userActivity = userActivity
                                )

                            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                            let running = ui.RunAsync deadline.Token

                            let sent text =
                                terminal.Output.Contains("\u001b]9;" + text + "\u0007", StringComparison.Ordinal)

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do!
                                                waitUntil
                                                    (TimeSpan.FromSeconds 2.)
                                                    (fun _ -> Task.FromResult ui.Running)
                                                    "terminal started"

                                            terminal.Push "\u001b[O"
                                            do! lost.Task.WaitAsync deadline.Token
                                            Expect.isFalse ui.WindowFocused "focus-out reaches the UI"
                                            ui.NotifyAttention("galatea", "first", false)

                                            do!
                                                waitUntil
                                                    (TimeSpan.FromSeconds 2.)
                                                    (fun _ -> Task.FromResult(sent "first"))
                                                    "first attention emitted"

                                            ui.NotifyAttention("galatea", "older", false)
                                            ui.NotifyAttention("galatea", "newer", false)
                                            Expect.isFalse (sent "newer") "second attention cannot go out immediately"

                                            terminal.Push "\u001b[I"
                                            do! gained.Task.WaitAsync deadline.Token

                                            Expect.isTrue
                                                ui.WindowFocused
                                                "focus-in reaches the UI during the attention cooldown"

                                            Expect.equal
                                                (Volatile.Read(&activity))
                                                0
                                                "focus reports are not user activity"

                                            do!
                                                waitUntil
                                                    (TimeSpan.FromSeconds 4.)
                                                    (fun _ -> Task.FromResult(sent "newer"))
                                                    "the idle loop wakes at the attention deadline"

                                            Expect.isFalse (sent "older") "the queued attention was coalesced"

                                        })
                                    (fun () ->
                                        task {
                                            ui.Stop()
                                            do! running
                                        })
                        }

                    testCaseTask "reopening the terminal resets window focus and attention cooldown"
                    <| fun () ->
                        task {
                            let terminal = TestTerminalDevice(70, 20)
                            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 8.)

                            let lost = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let gained =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let focusChanged =
                                fun focused -> (if focused then gained else lost).TrySetResult() |> ignore

                            let ui =
                                UiApp(
                                    terminal,
                                    (fun () -> UiFrame.Plain(Ui.button "Ready" ignore)),
                                    focusChanged = focusChanged
                                )

                            let run action =
                                let running = ui.RunAsync deadline.Token

                                withAsyncCleanup action (fun () ->
                                    task {
                                        ui.Stop()
                                        do! running
                                    })

                            let sent count =
                                terminal.Output
                                |> Seq.filter ((=) '\u0007')
                                |> Seq.length
                                |> (=) count
                                |> Task.FromResult

                            do!
                                run (fun () ->
                                    task {
                                        terminal.Push "\u001b[O"
                                        do! lost.Task.WaitAsync deadline.Token
                                        ui.NotifyAttention("galatea", "before", true)
                                        do! waitUntil (TimeSpan.FromSeconds 2.) (fun _ -> sent 1) "first bell"
                                    })

                            do!
                                run (fun () ->
                                    task {
                                        do! gained.Task.WaitAsync deadline.Token
                                        Expect.isTrue ui.WindowFocused "a fresh run starts focused"
                                        ui.NotifyAttention("galatea", "after", true)
                                        do! waitUntil (TimeSpan.FromSeconds 1.) (fun _ -> sent 2) "bell in the new run"
                                    })
                        }

                    testCaseTask "control bounds wait for layout after screen text becomes visible"
                    <| fun () ->
                        task {
                            use written = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                            let holdVisible (text: string) (token: CancellationToken) =
                                if text.Contains "VISIBLE" then
                                    written.Set()
                                    release.Wait token

                            let presentation = TestPresentation(afterWrite = holdVisible)

                            let app, running =
                                startView
                                    presentation
                                    (fun () -> Ui.button "VISIBLE" ignore |> Ui.key "control")
                                    cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! awaited1 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    written.WaitHandle,
                                                    TimeSpan.FromSeconds 5.
                                                )

                                            Expect.isTrue (awaited1) "frame bytes reach the screen"
                                            let raw = presentation.Device :?> TestTerminalDevice

                                            Expect.isTrue
                                                (raw.Contains "VISIBLE")
                                                "the virtual screen already shows the bytes"

                                            Expect.isFalse
                                                (presentation.ScreenContains "VISIBLE")
                                                "the test screen awaits commit"

                                            Expect.isNone
                                                (presentation.Bounds "control")
                                                "visible bytes precede layout commit"

                                            let bounds = presentation.WaitForBounds("control", cancellation.Token)

                                            Expect.isFalse
                                                bounds.IsCompleted
                                                "the bounds waiter does not accept screen text alone"

                                            release.Set()
                                            let! committed = bounds

                                            Expect.isGreaterThan
                                                committed.Width
                                                0
                                                "the committed control has usable bounds"

                                            return
                                                Expect.equal
                                                    (presentation.Bounds "control")
                                                    (Some committed)
                                                    "the waiter returns committed bounds"
                                        })
                                    (fun () ->
                                        task {
                                            release.Set()
                                            return! stopView app running
                                        }))
                        }

                    testCaseTask "double Escape previews turns and Enter restores the selected prompt"
                    <| fun () ->
                        task {
                            for columns, lines in [ 80, 24; 40, 12 ] do
                                use peer = new ClientConnectionFixture()
                                use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                                let presentation = TestPresentation(columns, lines)

                                let running =
                                    TerminalClient.runWith
                                        presentation.Device
                                        presentation.Attachments
                                        (fun _ -> Ok())
                                        (Path.GetTempPath())
                                        "main"
                                        peer.Connection
                                        cancellation.Token

                                let notify value =
                                    task { return! peer.Notify(value, cancellation.Token) }

                                let wait text =
                                    task { return! presentation.WaitFor(text, cancellation.Token) }

                                do!
                                    (Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                let session =
                                                    {
                                                        group_id = None
                                                        session = "session-id"
                                                        selector = "main"
                                                        title = None
                                                        preview = ""
                                                        parent = None
                                                        state = SessionRunState.Idle
                                                        stepping = false
                                                        binding =
                                                            {
                                                                provider = None
                                                                model = "echo"
                                                                reasoning_effort = None
                                                                tools = []
                                                                permission_mode = SessionPermissionMode.Ask
                                                            }
                                                        todos = None
                                                        question = None
                                                        root = "session-id"
                                                        profile = None
                                                        workspace =
                                                            WorkspaceSnapshot.Dir(
                                                                Path.GetTempPath(),
                                                                SnapshotAccess.ReadWrite
                                                            )
                                                        head = Some "2"
                                                        budget_limit = None
                                                        revision = 0L
                                                        instance = "fixture"
                                                        tokens_charged = 0L
                                                        context =
                                                            {
                                                                estimated_tokens = None
                                                                window_tokens = 10000L
                                                            }
                                                    }

                                                do! notify (ServerFrame.Event(HostEvent.Session session))

                                                let! history =
                                                    expectRequest
                                                        peer
                                                        peer
                                                        presentation
                                                        cancellation.Token
                                                        "history"
                                                        (function
                                                         | Request.ReadHistory(_,
                                                                               {
                                                                                   view = HistoryReadView.Conversation _
                                                                               }) -> true
                                                         | _ -> false)


                                                do!
                                                    notify (
                                                        ServerFrame.Reply(
                                                            HostReply.History(
                                                                Request.id history,
                                                                peer.HistorySession(Request.id history),
                                                                HistoryReply.Conversation
                                                                    {
                                                                        snapshot = Some 2L
                                                                        messages =
                                                                            [
                                                                                HistoryResponseFixtures.user
                                                                                    "session-id"
                                                                                    "1"
                                                                                    None
                                                                                    1L
                                                                                    "older prompt"
                                                                                HistoryResponseFixtures.user
                                                                                    "session-id"
                                                                                    "2"
                                                                                    (Some "1")
                                                                                    2L
                                                                                    "latest prompt"
                                                                            ]
                                                                        tasks = []
                                                                        cursor = None
                                                                    }
                                                            )
                                                        )
                                                    )

                                                do! wait "latest prompt"

                                                do!
                                                    notify (
                                                        ServerFrame.Event(
                                                            HostEvent.Session
                                                                { session with
                                                                    state = SessionRunState.Running
                                                                    stepping = true
                                                                }
                                                        )
                                                    )

                                                do! wait "interrupt"
                                                presentation.Push "keep this draft"

                                                do!
                                                    presentation.WaitForEditorCursor(
                                                        "keep this draft".Length,
                                                        cancellation.Token
                                                    )


                                                do! presentation.TabToRegion("conversation", cancellation.Token)

                                                presentation.Push "\u001b"

                                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                                presentation.Push "\u001b"

                                                let! stop =
                                                    expectRequest
                                                        peer
                                                        peer
                                                        presentation
                                                        cancellation.Token
                                                        "Escape stops running work"
                                                        (function
                                                         | Request.Control(_, ControlRequest.Cancel _) -> true
                                                         | _ -> false)


                                                Expect.equal
                                                    (presentation.FocusedEditor |> Option.map fst)
                                                    (Some "keep this draft")
                                                    "stopping preserves newer typing"

                                                do!
                                                    notify (
                                                        ServerFrame.Reply(
                                                            HostReply.Accepted(
                                                                AdmissionKind.Control,
                                                                Request.id stop,
                                                                "session-id",
                                                                "stop-record",
                                                                2L
                                                            )
                                                        )
                                                    )


                                                do!
                                                    notify (
                                                        ServerFrame.Event(
                                                            HostEvent.Session
                                                                { session with
                                                                    state = SessionRunState.Idle
                                                                }
                                                        )
                                                    )


                                                do! presentation.WaitForAbsent("Esc interrupt", cancellation.Token)

                                                presentation.Push "\u0015"
                                                do! presentation.WaitForEditorCursor(0, cancellation.Token)
                                                presentation.Push "\u001b[27u"
                                                do! wait "Esc Esc rewind"
                                                presentation.Push "\u001b[27u"
                                                let impact = if columns = 40 then "0 turns" else "0 subsequent turns"
                                                do! wait impact
                                                do! wait "f fork"
                                                presentation.Push "\u001b"

                                                do! presentation.WaitForAbsent(impact, cancellation.Token)

                                                presentation.Push "\u001b[27u\u001b[27u"
                                                do! wait impact
                                                presentation.Push "\u001b[D"

                                                presentation.Push "\r"

                                                let! read =
                                                    expectRequest
                                                        peer
                                                        peer
                                                        presentation
                                                        cancellation.Token
                                                        "original input"
                                                        (function
                                                         | Request.ReadHistory(_,
                                                                               { view = HistoryReadView.InputDraft _ }) ->
                                                             true
                                                         | _ -> false)


                                                match read with
                                                | Request.ReadHistory(_,
                                                                      {
                                                                          view = HistoryReadView.InputDraft input
                                                                      }) ->
                                                    Expect.equal input.value "1" "Left selects the older turn"
                                                | _ -> failtest "expected input read"

                                                do!
                                                    notify (
                                                        ServerFrame.Reply(
                                                            HostReply.History(
                                                                Request.id read,
                                                                peer.HistorySession(Request.id read),
                                                                HistoryReply.InputDraft
                                                                    {
                                                                        input = "1"
                                                                        text = "restored exact prompt"
                                                                    }
                                                            )
                                                        )
                                                    )


                                                let! rewind =
                                                    expectRequest
                                                        peer
                                                        peer
                                                        presentation
                                                        cancellation.Token
                                                        "rewind"
                                                        (function
                                                         | Request.Control(_, ControlRequest.Rewind(_, "1")) -> true
                                                         | _ -> false)


                                                do!
                                                    notify (
                                                        ServerFrame.Event(
                                                            HostEvent.Session { session with head = None }
                                                        )
                                                    )


                                                let! refresh =
                                                    expectRequest
                                                        peer
                                                        peer
                                                        presentation
                                                        cancellation.Token
                                                        "changed history"
                                                        (function
                                                         | Request.ReadHistory(_,
                                                                               {
                                                                                   view = HistoryReadView.Conversation _
                                                                               }) -> true
                                                         | _ -> false)


                                                do!
                                                    notify (
                                                        ServerFrame.Reply(
                                                            HostReply.History(
                                                                Request.id refresh,
                                                                peer.HistorySession(Request.id refresh),
                                                                HistoryReply.Conversation
                                                                    {
                                                                        snapshot = Some 3L
                                                                        messages = []
                                                                        tasks = []
                                                                        cursor = None
                                                                    }
                                                            )
                                                        )
                                                    )

                                                // Await the committed picker before dismissing it; a queued reply is not a frame.
                                                let! rewindScope = presentation.WaitForPanelScope(cancellation.Token)
                                                let prompts = rewindScope.key "prompts"
                                                let! _ = presentation.WaitForBounds(prompts, cancellation.Token)
                                                presentation.Push "\u001b"

                                                do! presentation.WaitForNoBounds(prompts, cancellation.Token)

                                                do! presentation.TabToRegion("composer", cancellation.Token)
                                                presentation.Push "\u0004"
                                                do! wait "Unconfirmed"

                                                Expect.isFalse
                                                    running.IsCompleted
                                                    "empty-composer exit preserves pending recovery"

                                                let! alertsScope = presentation.WaitForPanelScope(cancellation.Token)
                                                let alertsScroll = alertsScope.key "scroll"
                                                let! _ = presentation.WaitForBounds(alertsScroll, cancellation.Token)

                                                presentation.Push "\u001b"

                                                do! presentation.WaitForNoBounds(alertsScroll, cancellation.Token)

                                                do! presentation.TabToRegion("composer", cancellation.Token)
                                                presentation.Push "\u001b[27u\u001b[27u"
                                                do! wait (if columns = 40 then "Confirm" else "Confirm pending rewind")

                                                let! reopened = presentation.WaitForPanelScope(cancellation.Token)

                                                do!
                                                    presentation.WaitForFocusedMetric(
                                                        reopened.key "prompts",
                                                        cancellation.Token
                                                    )

                                                presentation.Push "\r"

                                                let! retried =
                                                    expectRequest
                                                        peer
                                                        peer
                                                        presentation
                                                        cancellation.Token
                                                        "confirm pending rewind"
                                                        (function
                                                         | Request.Control(_, ControlRequest.Rewind _) -> true
                                                         | _ -> false)


                                                Expect.equal
                                                    retried
                                                    rewind
                                                    "normal prompt confirmation preserves the pending request identity and payload"

                                                do!
                                                    notify (
                                                        ServerFrame.Reply(
                                                            HostReply.Accepted(
                                                                AdmissionKind.Control,
                                                                Request.id rewind,
                                                                "session-id",
                                                                "rewind-record",
                                                                3L
                                                            )
                                                        )
                                                    )


                                                do!
                                                    presentation.WaitForEditorCursor(
                                                        "restored exact prompt".Length,
                                                        cancellation.Token
                                                    )


                                                Expect.equal
                                                    (presentation.FocusedEditor |> Option.map fst)
                                                    (Some "restored exact prompt")
                                                    "confirmation returns an editable draft"

                                                do!
                                                    notify (
                                                        ServerFrame.Event(
                                                            HostEvent.Session
                                                                { session with
                                                                    state = SessionRunState.Running
                                                                }
                                                        )
                                                    )


                                                do! presentation.TabToRegion("conversation", cancellation.Token)

                                                presentation.Push "\u001b"

                                                do!
                                                    presentation.WaitForFocusedMetric(
                                                        "composer:editor",
                                                        cancellation.Token
                                                    )


                                                return
                                                    Expect.equal
                                                        (presentation.FocusedEditor |> Option.map fst)
                                                        (Some "restored exact prompt")
                                                        "reading the conversation and returning preserves the draft"
                                            })
                                        (fun () ->
                                            task {
                                                cancellation.Cancel()
                                                return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                            }))
                        }
                    testCaseTask "explicit host shutdown bypasses pending TUI admission"
                    <| fun () ->
                        task {
                            use peer = new ClientConnectionFixture()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

                            let release =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let connection =
                                { new IClientConnection with
                                    member _.Read token = peer.Connection.Read token
                                    member _.Reconnect token = peer.Connection.Reconnect token
                                    member _.Close() = peer.Connection.Close()

                                    member _.Send(request, token) =
                                        task {
                                            let! result = peer.Connection.Send(request, token)

                                            match request with
                                            | Request.Message _ -> do! release.Task.WaitAsync token
                                            | _ -> ()

                                            return result
                                        }
                                }

                            let presentation = TestPresentation()

                            let running =
                                TerminalClient.runWith
                                    presentation.Device
                                    presentation.Attachments
                                    (fun _ -> Ok())
                                    "/tmp"
                                    "main"
                                    connection
                                    cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do!
                                                peer.Notify(
                                                    ServerFrame.Event(HostEvent.Host { instance = "test-host" }),
                                                    cancellation.Token
                                                )


                                            presentation.Push "\u0010status\r"
                                            do! presentation.WaitFor("◇ Status", cancellation.Token)

                                            let! statusRequest =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "host status"
                                                    (function
                                                     | Request.HostStatus _ -> true
                                                     | _ -> false)

                                            do!
                                                peer.Notify(
                                                    ServerFrame.Reply(
                                                        HostReply.HostStatus(
                                                            Request.id statusRequest,
                                                            QueryResponseFixtures.hostStatus
                                                        )
                                                    ),
                                                    cancellation.Token
                                                )

                                            do! presentation.WaitFor("PID", cancellation.Token)

                                            Expect.isFalse
                                                (presentation.ScreenContains "Launch mode")
                                                "Status omits host mode"

                                            presentation.Push "\u001b"
                                            do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                                            presentation.Push "pending message\r"

                                            let! awaited62 =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "held message"
                                                    (function
                                                     | Request.Message _ -> true
                                                     | _ -> false)

                                            awaited62 |> ignore
                                            presentation.Push "\u0010quit agent\r"

                                            let! awaited63 =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "immediate host shutdown"
                                                    (function
                                                     | Request.QuitAgent _ -> true
                                                     | _ -> false)

                                            awaited63 |> ignore

                                            return
                                                Expect.isFalse
                                                    release.Task.IsCompleted
                                                    "shutdown request bypassed the blocked message sender"
                                        })
                                    (fun () ->
                                        task {
                                            release.TrySetResult() |> ignore
                                            cancellation.Cancel()
                                            return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                        }))
                        }
                    testCaseTask "editing a draft model in Settings clears effort when switching to an unknown model"
                    <| fun () ->
                        task {
                            let directory =
                                Path.GetFullPath(
                                    Path.Combine(
                                        Path.GetTempPath(),
                                        "galatea-settings-work-" + Guid.NewGuid().ToString("N")
                                    )
                                )

                            Directory.CreateDirectory directory |> ignore
                            use peer = new ClientConnectionFixture()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

                            try
                                let reader = peer
                                let writer = peer
                                let presentation = TestPresentation()

                                let running =
                                    TerminalClient.runWith
                                        presentation.Device
                                        presentation.Attachments
                                        (fun _ -> Error "No graphical clipboard session is available.")
                                        directory
                                        "main"
                                        peer.Connection
                                        cancellation.Token

                                let projectSettings =
                                    TestJson.text (
                                        TestJson.objectValue
                                            [
                                                "version", box ("project-v1")
                                                "saved",
                                                box (
                                                    (TestJson.objectValue
                                                        [ "kind", box ("openai"); "model", box ("echo") ])
                                                )
                                                "project",
                                                box (
                                                    (TestJson.objectValue
                                                        [
                                                            "workdir", box (directory)
                                                            "provider", box ("openai")
                                                            "model", box ("inherited-model")
                                                            "reasoning_effort", box ("high")
                                                        ])
                                                )
                                                "model_choices", box ([| "echo"; "selected-model" |])
                                                "reasoning_choices", box ([| "high" |])
                                            ]
                                    )

                                let! initial =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "initial settings"
                                        (function
                                         | SettingsRequest _ -> true
                                         | _ -> false)


                                do! sendQuery writer "settings" (Request.id initial) projectSettings cancellation.Token

                                do! presentation.WaitFor("❯ ", cancellation.Token)
                                presentation.Push("\u0010settings\r")

                                let! settings =
                                    expectRequest reader writer presentation cancellation.Token "Settings" (function
                                        | SettingsRequest(_, body) when ClientJson.text "kind" body = "get" -> true
                                        | _ -> false)


                                do! sendQuery writer "settings" (Request.id settings) projectSettings cancellation.Token

                                do!
                                    Galatea.TestSupport.TestWait.Until(
                                        (fun () ->
                                            presentation.Screen.Split('\n')
                                            |> Array.exists (fun (r: string) ->
                                                r.Contains "Reasoning effort" && r.Contains "high")),
                                        TimeSpan.FromSeconds 3.
                                    )
                                    |> fun t ->
                                        task {
                                            let! ok = t
                                            Expect.isTrue ok "Reasoning effort shows high"
                                        }

                                do! presentation.TabToMetric("settings:list:settings-fields", cancellation.Token)

                                presentation.Push("\r")

                                let! pickerSettings =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "model picker settings"
                                        (function
                                         | SettingsRequest(_, body) when ClientJson.text "kind" body = "get" -> true
                                         | _ -> false)

                                do!
                                    sendQuery
                                        writer
                                        "settings"
                                        (Request.id pickerSettings)
                                        projectSettings
                                        cancellation.Token

                                do! replyToModelDiscovery reader writer presentation cancellation.Token None
                                do! presentation.WaitFor("Fixture discovery offline.", cancellation.Token)
                                do! presentation.WaitForFocusedMetric("model-picker:list", cancellation.Token)
                                presentation.Push("\r")

                                do!
                                    presentation.WaitForFocusedMetric(
                                        "model-picker:entry:custom-model",
                                        cancellation.Token
                                    )

                                presentation.Push("\u0001\u000bselected-model\r")

                                let! write =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "global model update"
                                        (function
                                         | Request.Settings(_, SettingsRequest.Update _) -> true
                                         | _ -> false)

                                match write with
                                | Request.Settings(id,
                                                   SettingsRequest.Update("project-v1",
                                                                          [ ConfigurationSection.Model(Some model) ])) ->
                                    Expect.equal model.model "selected-model" "the new model becomes the default"
                                    Expect.isNone model.reasoning_effort "the default effort is cleared"

                                    use original = JsonDocument.Parse projectSettings
                                    let previous = SettingsFixtures.snapshot original.RootElement

                                    let updated =
                                        { previous with
                                            version = "project-v2"
                                            config =
                                                { previous.config with
                                                    model = Some model
                                                }
                                        }

                                    do!
                                        writer.Notify(
                                            ServerFrame.Reply(HostReply.Settings(id, updated)),
                                            cancellation.Token
                                        )
                                | other -> failtestf "Expected a versioned model update, got %O" other

                                do!
                                    presentation.WaitForFocusedMetric(
                                        "settings:list:settings-fields",
                                        cancellation.Token
                                    )

                                do!
                                    Galatea.TestSupport.TestWait.Until(
                                        (fun () ->
                                            presentation.Screen.Split('\n')
                                            |> Array.exists (fun (r: string) ->
                                                r.Contains "Reasoning effort" && r.Contains "Manual")),
                                        TimeSpan.FromSeconds 3.
                                    )
                                    |> fun t ->
                                        task {
                                            let! ok = t
                                            Expect.isTrue ok "Unknown model opens manual effort settings"
                                        }

                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                                presentation.Push("first message\r")

                                let! submitted =
                                    expectRequest reader writer presentation cancellation.Token "first message" (function
                                        | Request.Message value when not value.context_only -> true
                                        | _ -> false)


                                match submitted with
                                | Request.Message value ->
                                    Expect.equal
                                        (Message.model value)
                                        (Some "selected-model")
                                        "the edited draft model is sent"

                                    match value.target with
                                    | MessageTarget.Selector(_, setup) ->
                                        Expect.equal
                                            setup.reasoning_effort
                                            (Galatea.Protocol.Change.Clear)
                                            "draft explicitly clears the previous model's effort"
                                    | _ -> failtest "Expected draft selector"
                                | _ -> failtest "Expected the first message."

                                cancellation.Cancel()

                                try
                                    do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                                with
                                | :? OperationCanceledException -> ()
                                | :? TimeoutException -> failtest "Settings regression test client did not stop."
                            finally
                                cancellation.Cancel()

                                cancellation.Cancel()

                                if Directory.Exists directory then
                                    Directory.Delete(directory, true)
                        }

                    testCaseTask "panel dismissal restores the exact control through resize and late replies"
                    <| fun () ->
                        task {
                            use peer = new ClientConnectionFixture()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                            let prefDir =
                                Path.Combine(Path.GetTempPath(), "galatea-auto-prefs-" + Guid.NewGuid().ToString("N"))

                            Directory.CreateDirectory prefDir |> ignore
                            let prefPath = Path.Combine(prefDir, "tui.json")

                            match ClientPresentationFixture.writePreferences prefPath ClientPreferences.defaults with
                            | Ok() -> ()
                            | Error err -> failtestf "Failed to write auto preferences: %s" err

                            try
                                let reader = peer
                                let writer = peer
                                let connection = peer.Connection
                                let presentation = TestPresentation(background = (0xfauy, 0xf8uy, 0xf5uy))

                                let running =
                                    TerminalClient.runWithPreferences
                                        presentation.Device
                                        presentation.Attachments
                                        (fun _ -> Ok())
                                        (Some prefPath)
                                        (Path.GetTempPath())
                                        "main"
                                        connection
                                        cancellation.Token

                                let! settings = (readRequest reader cancellation.Token)

                                do!
                                    send
                                        writer
                                        (ServerFrame.Reply(
                                            HostReply.Settings(Request.id settings, SettingsFixtures.unconfigured)
                                        ))
                                        cancellation.Token

                                let! initial, footerBounds, horizonBounds =
                                    presentation.WaitForFrame(
                                        "unconfigured composer and footer",
                                        (fun frame ->
                                            match
                                                frame.Bounds "footer.supporting", frame.Bounds "composer:horizon"
                                            with
                                            | Some footer, Some horizon when
                                                frame.ScreenContains "No model configured · Enter or /setup"
                                                && (frame.Bounds "footer.details").IsSome
                                                && frame.FocusedRegion = Some "composer"
                                                ->
                                                Some(frame, footer, horizon)
                                            | _ -> None),
                                        cancellation.Token
                                    )

                                Expect.isNone (initial.Bounds "header.ribbon") "the top row has no chrome"
                                let initialRows = initial.Screen.Split('\n')
                                let footerY = footerBounds.Y
                                let horizonY = horizonBounds.Y
                                let footer = initialRows[footerY]
                                let horizon = initialRows[horizonY]

                                Expect.isFalse
                                    (initial.ScreenContains "New session")
                                    "the draft needs no placeholder title"

                                Expect.isFalse (horizon.Contains "Idle") "ordinary draft omits routine execution state"
                                Expect.isFalse (horizon.Contains "echo") "the unconfigured horizon has no model label"

                                let titleCell =
                                    initial.Cell(
                                        footer.IndexOf(
                                            "No model configured · Enter or /setup",
                                            StringComparison.Ordinal
                                        ),
                                        footerY
                                    )
                                    |> Option.get

                                Expect.equal
                                    titleCell.Background
                                    (Nullable())
                                    "the main surface preserves the terminal default background"

                                Expect.isTrue
                                    titleCell.Foreground.HasValue
                                    "light terminals give status text an explicit ink"

                                let titleInk = titleCell.Foreground.Value

                                Expect.isTrue
                                    (TerminalTheme.contrast
                                        (Rgb(titleInk.R, titleInk.G, titleInk.B))
                                        (Rgb(0xfauy, 0xf8uy, 0xf5uy))
                                     >= 4.5)
                                    "status text remains readable against the reported light terminal background"

                                let inputY = initialRows |> Array.findIndex (fun row -> row.StartsWith("❯ "))

                                Expect.isTrue
                                    (initial.Bounds "composer:horizon" |> Option.exists (fun b -> b.Y = inputY - 1))
                                    "known terminal background keeps composer horizon above input"

                                Expect.equal footerY (inputY + 1) "supporting status begins directly below the composer"

                                for y = 0 to initialRows.Length - 1 do
                                    if abs (y - inputY) > 1 then
                                        for x = 0 to initialRows[y].Length - 1 do
                                            let cell = initial.Cell(x, y) |> Option.get

                                            Expect.isFalse
                                                cell.Background.HasValue
                                                (sprintf
                                                    "chrome and quiet controls (%d,%d) retain the terminal background"
                                                    x
                                                    y)

                                Expect.equal
                                    presentation.TerminalCursor
                                    (Some(2, inputY))
                                    "the terminal cursor sits at the insertion point"

                                Expect.stringContains
                                    footer
                                    "No model configured · Enter or /setup"
                                    "the datum prioritizes the active notice"

                                Expect.isFalse (horizon.Contains "Menu") "horizon has no menu labels"
                                presentation.Push("draft")
                                do! presentation.WaitFor("draft", cancellation.Token)
                                presentation.Push("\u001b[D")
                                presentation.Push("\u001b[17~")
                                do! Task.Delay(80, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedRegion
                                    (Some "composer")
                                    "legacy F6 does not move to the next region"

                                presentation.Push("\u001b[21~")
                                do! Task.Delay(80, cancellation.Token)

                                Expect.isFalse
                                    (presentation.ScreenContains "Find action")
                                    "legacy F10 does not open actions"

                                Expect.equal
                                    presentation.FocusedRegion
                                    (Some "composer")
                                    "legacy F10 leaves focus in the composer"

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 4))
                                    "legacy function keys leave the draft and cursor unchanged"

                                do! presentation.TabToRegion("conversation", cancellation.Token)
                                do! presentation.TabToRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 4))
                                    "Tab navigation preserves the draft and cursor"

                                presentation.Push("\u001b[H")
                                do! presentation.WaitForEditorCursor(0, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "Home moves to the start of the draft"

                                presentation.Push("\u0010Sessions")
                                do! presentation.WaitFor("❯ resume", cancellation.Token)

                                Expect.equal presentation.FocusedRegion (Some "omni") "omni-palette owns focus"

                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "Escape keeps draft untouched"

                                presentation.Push("\u0010Sessions\r")

                                let waitName expected =
                                    task {
                                        let timer = Stopwatch.StartNew()

                                        try
                                            while not (
                                                presentation.FocusedNode
                                                |> Option.exists (fun node -> matchesMetric expected node.MetricName)
                                            ) do
                                                if timer.Elapsed >= TimeSpan.FromSeconds 3. then
                                                    raise (OperationCanceledException())

                                                cancellation.Token.ThrowIfCancellationRequested()
                                                do! Task.Delay(20, cancellation.Token)

                                            return ()
                                        with :? OperationCanceledException ->
                                            return
                                                failtestf
                                                    "Expected focus %s, got %O in %O; client=%O %O. Screen: %s"
                                                    expected
                                                    (presentation.FocusedNode |> Option.map _.MetricName)
                                                    presentation.FocusedRegion
                                                    running.Status
                                                    running.Exception
                                                    presentation.Screen
                                    }

                                let! sessions =
                                    expectRequest reader writer presentation cancellation.Token "sessions" (function
                                        | Request.Sessions _ -> true
                                        | _ -> false)

                                let! groups =
                                    expectRequest reader writer presentation cancellation.Token "groups" (function
                                        | Request.Group(_, GroupRequest.List(None, None)) -> true
                                        | _ -> false)

                                do!
                                    writer.Notify(
                                        ServerFrame.Reply(
                                            HostReply.Group(Request.id groups, GroupReply.Listed([], None))
                                        ),
                                        cancellation.Token
                                    )

                                do! presentation.WaitForFocusedRegion("panel", cancellation.Token)
                                presentation.Resize(120, 30)
                                do! Task.Delay(80, cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                do!
                                    sendQuery
                                        writer
                                        "sessions"
                                        (Request.id sessions)
                                        "{\"entries\":[]}"
                                        cancellation.Token

                                do! Task.Delay(80, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "late reply does not redirect focus"

                                presentation.Push("\u001b[200~/Sessions\u001b[201~")
                                do! presentation.WaitForEditorCursor(9, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("/Sessionsdraft", 9))
                                    "pasted command remains in the composer before the draft"

                                do! Task.Delay(100, cancellation.Token)

                                Expect.equal peer.PendingRequests 0 "pasting a command does not send a request"

                                Expect.isFalse
                                    (presentation.ScreenContains "Enter run")
                                    "paste does not open omni-palette"

                                presentation.Push("\u001f")
                                do! presentation.WaitForEditorCursor(0, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "undo removes pasted literal slash text"

                                presentation.Push("\u0010Sessions\r")

                                let! narrowSessions =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "sessions at narrow width"
                                        (function
                                         | Request.Sessions _ -> true
                                         | _ -> false)

                                do! presentation.WaitForFocusedRegion("panel", cancellation.Token)
                                presentation.Resize(40, 16)
                                do! Task.Delay(80, cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "narrow dismissal restores the draft"

                                do!
                                    sendQuery
                                        writer
                                        "sessions"
                                        (Request.id narrowSessions)
                                        "{\"entries\":[]}"
                                        cancellation.Token

                                presentation.Resize(120, 30)

                                let! backgroundFrame =
                                    presentation.WaitForFrame(
                                        "120 by 30 frame before opening Rename",
                                        (fun frame -> if frame.Size = struct (120, 30) then Some frame else None),
                                        cancellation.Token
                                    )

                                let backgroundBeforeRename =
                                    Array.init 30 (fun y ->
                                        Array.init 120 (fun x -> (backgroundFrame.Cell(x, y) |> Option.get).Background))

                                presentation.Push("\u0010Rename")
                                do! presentation.WaitFor("❯ rename", cancellation.Token)
                                presentation.Push("\r")
                                do! presentation.WaitFor("Title", cancellation.Token)
                                let! scope = presentation.WaitForPanelScope(cancellation.Token)
                                do! presentation.WaitForFocusedMetric(scope.key "title", cancellation.Token)

                                let inlineBounds () =
                                    let frame = presentation.Frame.Value

                                    let backBounds =
                                        frame.Bounds(scope.key "heading")
                                        |> Option.defaultWith (fun () ->
                                            failtestf "Rename form lacks embedded heading: %s" frame.Screen)

                                    let submitBounds =
                                        frame.Bounds(scope.key "rename")
                                        |> Option.defaultWith (fun () ->
                                            failtestf "Rename form lacks Rename button: %s" frame.Screen)

                                    let rows = frame.Screen.Split('\n')
                                    let first = backBounds.Y
                                    let last = submitBounds.Y

                                    {
                                        X = 0
                                        Y = first
                                        Width = rows[first].Length
                                        Height = last - first + 1
                                    }

                                let compactBounds = inlineBounds ()

                                Expect.isLessThan
                                    compactBounds.Height
                                    10
                                    "a short form does not reserve a list-sized dialog"

                                Expect.isGreaterThan
                                    (presentation.FocusedNode |> Option.get).Bounds.Width
                                    50
                                    "short labels leave space for the value"

                                presentation.Resize(28, 12)
                                do! Task.Delay(100, cancellation.Token)

                                Expect.isGreaterThan
                                    (presentation.FocusedNode |> Option.get).Bounds.Width
                                    12
                                    "narrow form inputs retain most of the available width"

                                presentation.Push("kept title")
                                do! presentation.WaitFor("kept title", cancellation.Token)
                                presentation.Resize(120, 30)
                                do! Task.Delay(100, cancellation.Token)
                                let resizedBounds = inlineBounds ()
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "closing the inline Rename form restores the draft"

                                do! presentation.WaitForAbsent("◇ Rename", cancellation.Token)

                                for y = resizedBounds.Y to resizedBounds.Y + resizedBounds.Height - 1 do
                                    for x = resizedBounds.X to resizedBounds.X + resizedBounds.Width - 1 do
                                        Expect.equal
                                            (presentation.Cell(x, y) |> Option.get).Background
                                            (backgroundBeforeRename[y][x])
                                            "closing the inline form restores the underlying background without residue"

                                presentation.Push("\u0010Search")
                                do! presentation.WaitFor("❯ search", cancellation.Token)
                                presentation.Push("\r")
                                do! presentation.WaitFor("◇ Search", cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                                do! presentation.TabToRegion("conversation", cancellation.Token)
                                do! presentation.TabToRegion("composer", cancellation.Token)
                                presentation.Push("\u0010Help")
                                do! presentation.WaitFor("❯ help", cancellation.Token)
                                presentation.Push("\r")
                                do! presentation.WaitFor("shortcuts", cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "panel navigation preserves the editor and cursor"

                                do! presentation.TabToRegion("conversation", cancellation.Token)
                                do! presentation.TabToRegion("composer", cancellation.Token)
                                presentation.Push("\u001b[F\u001b[D")
                                do! waitName "composer:editor"
                                presentation.Push("X")
                                do! presentation.WaitFor("drafXt", cancellation.Token)
                                presentation.Push("\u001b[H")
                                do! presentation.WaitForEditorCursor(0, cancellation.Token)
                                presentation.Push("\u0010Sessions")
                                do! presentation.WaitFor("❯ resume", cancellation.Token)
                                presentation.Push("\r")

                                let! sessions =
                                    expectRequest reader writer presentation cancellation.Token "sessions" (function
                                        | Request.Sessions _ -> true
                                        | _ -> false)


                                do!
                                    sendQuery
                                        writer
                                        "sessions"
                                        (Request.id sessions)
                                        "{\"entries\":[]}"
                                        cancellation.Token

                                do! presentation.WaitFor("◇ Hub", cancellation.Token)
                                do! waitName "hub:list"
                                presentation.Push "/"
                                do! waitName "hub:entry:hub-query"

                                for hidden in [ "Directory (exact)"; "Alerts only"; "State: all"; "New session" ] do
                                    Expect.isFalse (presentation.ScreenContains hidden) ("Resume omits " + hidden)

                                presentation.Push("src/project\r")

                                let! filtered =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "filtered sessions"
                                        (function
                                         | Request.Sessions(_, query) ->
                                             query.query = Some "src/project" && query.directory.IsNone
                                         | _ -> false)

                                do!
                                    sendQuery
                                        writer
                                        "sessions"
                                        (Request.id filtered)
                                        "{\"entries\":[]}"
                                        cancellation.Token

                                do! waitName "hub:list"
                                do! presentation.WaitFor("⌕ src/project", cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForAbsent("⌕ src/project", cancellation.Token)
                                do! waitName "hub:list"
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("drafXt", 0))
                                    "searching Sessions preserves the draft and cursor"

                                presentation.Push("\u0003")

                                while presentation.FocusedEditor <> Some("", 0) do
                                    do! Task.Delay(20, cancellation.Token)

                                presentation.Push("\u0003")
                                do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                            finally
                                cancellation.Cancel()

                                if Directory.Exists prefDir then
                                    Directory.Delete(prefDir, true)
                        }
                    testCaseTask "keyboard workflow configures and inspects a conversation"
                    <| fun () ->
                        task {
                            if OperatingSystem.IsLinux() then
                                let directory =
                                    Path.Combine(Path.GetTempPath(), "galatea-work-" + Guid.NewGuid().ToString("N"))

                                Directory.CreateDirectory directory |> ignore
                                use peer = new ClientConnectionFixture()
                                use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

                                try
                                    let reader = peer
                                    let writer = peer
                                    let presentation = TestPresentation()

                                    let running =
                                        TerminalClient.runWith
                                            presentation.Device
                                            presentation.Attachments
                                            (fun _ -> Error "No graphical clipboard session is available.")
                                            directory
                                            "main"
                                            peer.Connection
                                            cancellation.Token

                                    let! initial =
                                        expectRequest
                                            reader
                                            writer
                                            presentation
                                            cancellation.Token
                                            "initial settings"
                                            (function
                                             | SettingsRequest _ -> true
                                             | _ -> false)


                                    do! sendQuery writer "settings" (Request.id initial) testSettings cancellation.Token

                                    do! presentation.WaitFor("❯ ", cancellation.Token)
                                    presentation.Push("\u0010new session\r")
                                    do! Task.Delay(100, cancellation.Token)
                                    presentation.Push("\u0010model\r")

                                    let! modelRequest =
                                        expectRequest
                                            reader
                                            writer
                                            presentation
                                            cancellation.Token
                                            "model settings"
                                            (function
                                             | SettingsRequest(_, body) when
                                                 ClientJson.text "kind" body = "get"
                                                 && (ClientJson.field "workdir" body |> Option.isNone)
                                                 ->
                                                 true
                                             | _ -> false)


                                    do!
                                        sendQuery
                                            writer
                                            "settings"
                                            (Request.id modelRequest)
                                            testSettings
                                            cancellation.Token

                                    let waitKvRow (key: string) (value: string) =
                                        Galatea.TestSupport.TestWait.Until(
                                            (fun () ->
                                                presentation.Screen.Split('\n')
                                                |> Array.exists (fun r -> r.Contains key && r.Contains value)),
                                            TimeSpan.FromSeconds 3.
                                        )
                                        |> fun t ->
                                            task {
                                                let! ok = t

                                                if not ok then
                                                    failtestf
                                                        "Expected KV row %O -> %O. Screen:\n%s"
                                                        key
                                                        value
                                                        presentation.Screen
                                            }

                                    do! presentation.WaitFor("Select model · openai / echo", cancellation.Token)

                                    do!
                                        replyToModelDiscovery
                                            reader
                                            writer
                                            presentation
                                            cancellation.Token
                                            (Some [ "echo"; "review-model" ])

                                    do! presentation.WaitFor("❯ echo · ✓", cancellation.Token)

                                    let focusByKeyboard target key =
                                        task {
                                            let mutable steps = 0

                                            let focused () =
                                                presentation.FocusedNode
                                                |> Option.exists (fun node -> matchesMetric target node.MetricName)

                                            while not (focused ()) && steps < 30 do
                                                presentation.Push(key)
                                                do! Task.Delay(30, cancellation.Token)
                                                steps <- steps + 1

                                            return
                                                Expect.isTrue
                                                    (focused ())
                                                    (sprintf
                                                        "keyboard can focus %s; bounds=%O"
                                                        target
                                                        presentation.FocusBounds)
                                        }

                                    do! presentation.WaitForFocusedMetric("model-picker:list", cancellation.Token)
                                    presentation.Push("\u001b[B\r")
                                    do! presentation.WaitForAbsent("Select model", cancellation.Token)

                                    let! saved =
                                        expectRequest
                                            reader
                                            writer
                                            presentation
                                            cancellation.Token
                                            "model defaults"
                                            (function
                                             | Request.Settings(_,
                                                                SettingsRequest.Update("v1",
                                                                                       [ ConfigurationSection.Model(Some model) ])) ->
                                                 model.model = "review-model" && model.reasoning_effort.IsNone
                                             | _ -> false)

                                    do! sendQuery writer "settings" (Request.id saved) testSettings cancellation.Token
                                    presentation.Push("summarize the note\r")

                                    let! submitted =
                                        expectRequest
                                            reader
                                            writer
                                            presentation
                                            cancellation.Token
                                            "new message"
                                            (function
                                             | Request.Message value when not value.context_only -> true
                                             | _ -> false)


                                    let message =
                                        match submitted with
                                        | Request.Message value -> value
                                        | _ -> failtest "Expected message."

                                    Expect.equal message.text "summarize the note" "composer sends the draft"

                                    Expect.equal
                                        (Message.model message)
                                        (Some "review-model")
                                        "selected draft model is sent"

                                    Expect.equal
                                        (Message.workdir message)
                                        (Some(AbsolutePath.create directory))
                                        "the launch directory is sent with the first message"

                                    Expect.notEqual
                                        (Message.selector message)
                                        (Some "main")
                                        "New conversation uses a fresh selector"

                                    let rootId = SessionTarget.ofSelector (Message.selector message).Value

                                    do!
                                        (send
                                            writer
                                            (ServerFrame.Reply(
                                                HostReply.Accepted(
                                                    AdmissionKind.Message,
                                                    message.id,
                                                    rootId,
                                                    "input-id",
                                                    1L
                                                )
                                            ))
                                            cancellation.Token)


                                    let session =
                                        {
                                            group_id = None
                                            session = rootId
                                            selector = (Message.selector message).Value
                                            title = None
                                            preview = ""
                                            parent = None
                                            state = SessionRunState.Idle
                                            stepping = false
                                            binding =
                                                {
                                                    provider = None
                                                    model = "review-model"
                                                    reasoning_effort = None
                                                    tools = []
                                                    permission_mode = SessionPermissionMode.Ask
                                                }
                                            todos = None
                                            question = None
                                            root = rootId
                                            profile = None
                                            workspace = WorkspaceSnapshot.Dir(directory, SnapshotAccess.ReadWrite)
                                            head = None
                                            budget_limit = None
                                            revision = 0L
                                            instance = "fixture"
                                            tokens_charged = 0L
                                            context =
                                                {
                                                    estimated_tokens = None
                                                    window_tokens = 10000L
                                                }
                                        }

                                    do! (send writer (ServerFrame.Event(HostEvent.Session session)) cancellation.Token)

                                    do!
                                        (send
                                            writer
                                            (HistoryResponseFixtures.reply rootId "reply-call" 2L "review answer")
                                            cancellation.Token)

                                    do! presentation.WaitFor("review answer", cancellation.Token)
                                    presentation.Push("\u0010search\r")
                                    do! presentation.WaitFor("◇ Search", cancellation.Token)
                                    presentation.Push("review\r")

                                    let! searchHistory =
                                        expectRequest
                                            reader
                                            writer
                                            presentation
                                            cancellation.Token
                                            "conversation search"
                                            (function
                                             | HistoryRequest(_, body) when
                                                 ClientJson.text
                                                     "query"
                                                     (body.GetProperty("view").GetProperty("conversation_query"))
                                                     =
                                                     "review"
                                                 ->
                                                 true
                                             | _ -> false)


                                    match searchHistory with
                                    | HistoryRequest(_, body) ->
                                        Expect.equal
                                            (ClientJson.text "session" body)
                                            rootId
                                            "search targets selected conversation"
                                    | _ -> failtest "Expected conversation search."

                                    do!
                                        sendQuery
                                            writer
                                            "history"
                                            (Request.id searchHistory)
                                            """{"entries":[{"id":"stream:reply-call","text":"review answer"}]}"""
                                            cancellation.Token

                                    do! presentation.WaitFor("Assistant · review answer", cancellation.Token)
                                    presentation.Push("\u001b")
                                    do! presentation.WaitForEditorCursor(0, cancellation.Token)

                                    Expect.equal
                                        presentation.FocusedEditor
                                        (Some("", 0))
                                        "first Escape clears the focused query"

                                    presentation.Push("\u001b")
                                    do! presentation.WaitForAbsent("◇ Search", cancellation.Token)

                                    presentation.Push("\u0010copy\r")

                                    // The stored reply is exact, so copying needs no further read.
                                    do!
                                        presentation.WaitFor(
                                            "No graphical clipboard session is available.",
                                            cancellation.Token
                                        )

                                    do! presentation.TabToRegion("composer", cancellation.Token)
                                    presentation.Push("\u0010model\r")

                                    let! reopenedModel =
                                        expectRequest
                                            reader
                                            writer
                                            presentation
                                            cancellation.Token
                                            "reopened model settings"
                                            (function
                                             | SettingsRequest(_, body) when
                                                 ClientJson.text "kind" body = "get"
                                                 && (ClientJson.field "workdir" body |> Option.isNone)
                                                 ->
                                                 true
                                             | _ -> false)


                                    do!
                                        sendQuery
                                            writer
                                            "settings"
                                            (Request.id reopenedModel)
                                            testSettings
                                            cancellation.Token

                                    do! presentation.WaitFor("Select model · openai / review-model", cancellation.Token)

                                    presentation.Push("\u001b")
                                    do! presentation.WaitForAbsent("Select model", cancellation.Token)
                                    presentation.Push("!")
                                    do! presentation.WaitFor("! Shell", cancellation.Token)

                                    let waitLocalText expected =
                                        task {
                                            let timer = Stopwatch.StartNew()

                                            while presentation.FocusedEditor |> Option.map fst <> Some expected do
                                                if timer.Elapsed >= TimeSpan.FromSeconds 3. then
                                                    failtestf
                                                        "Expected local command %O, got %O. Screen: %s"
                                                        expected
                                                        presentation.FocusedEditor
                                                        presentation.Screen

                                                cancellation.Token.ThrowIfCancellationRequested()
                                                do! Task.Delay(20, cancellation.Token)

                                            return ()
                                        }

                                    do! waitLocalText ""
                                    presentation.Push("pending-local-command")
                                    do! waitLocalText "pending-local-command"
                                    presentation.Push("\u001b")
                                    do! presentation.WaitForAbsent("! Shell", cancellation.Token)
                                    presentation.Push("!")
                                    do! presentation.WaitFor("! Shell", cancellation.Token)
                                    do! waitLocalText "pending-local-command"
                                    presentation.Push("\u001b")
                                    do! presentation.WaitForAbsent("! Shell", cancellation.Token)

                                    let child =
                                        { session with
                                            session = "child-id"
                                            selector = "child"
                                            title = Some "Child analysis"
                                            parent = Some rootId
                                        }

                                    do! (send writer (ServerFrame.Event(HostEvent.Session child)) cancellation.Token)
                                    presentation.Push("\u0010sessions\r")

                                    let! sessionList =
                                        expectRequest
                                            reader
                                            writer
                                            presentation
                                            cancellation.Token
                                            "session list"
                                            (function
                                             | Request.Sessions _ -> true
                                             | _ -> false)


                                    match sessionList with
                                    | Request.Sessions(_, body) ->
                                        Expect.equal
                                            body.query
                                            None
                                            "Sessions starts unfiltered after conversation search"
                                    | _ -> failtest "Expected Sessions query."

                                    let sessionsBody =
                                        TestJson.text (
                                            TestJson.objectValue
                                                [
                                                    "entries",
                                                    box (
                                                        [|
                                                            (TestJson.objectValue
                                                                [
                                                                    "session", box (rootId)
                                                                    "selector", box ((Message.selector message).Value)
                                                                    "title", box ("Root analysis")
                                                                    "preview", box ("")
                                                                    "parent", box ("")
                                                                    "state", box ("idle")
                                                                    "activity", box ("Idle")
                                                                    "priority", box (2)
                                                                    "last_activity", box (2)
                                                                    "workspace",
                                                                    box (
                                                                        WorkspaceSnapshot.Dir(
                                                                            directory,
                                                                            SnapshotAccess.ReadWrite
                                                                        )
                                                                    )
                                                                ])
                                                            (TestJson.objectValue
                                                                [
                                                                    "session", box ("child-id")
                                                                    "selector", box ("child")
                                                                    "title", box ("Child analysis")
                                                                    "preview", box ("")
                                                                    "parent", box (rootId)
                                                                    "state", box ("idle")
                                                                    "activity", box ("Idle")
                                                                    "priority", box (2)
                                                                    "last_activity", box (3)
                                                                    "workspace",
                                                                    box (
                                                                        WorkspaceSnapshot.Dir(
                                                                            directory,
                                                                            SnapshotAccess.ReadWrite
                                                                        )
                                                                    )
                                                                ])
                                                        |]
                                                    )
                                                    "cursor", box ("")
                                                ]
                                        )

                                    do!
                                        sendQuery
                                            writer
                                            "sessions"
                                            (Request.id sessionList)
                                            sessionsBody
                                            cancellation.Token

                                    do! presentation.WaitFor("◇ Hub", cancellation.Token)

                                    Expect.isFalse
                                        (presentation.ScreenContains "⌕ review"
                                         || presentation.ScreenContains "⌕  review")
                                        "conversation search does not filter the Sessions list"

                                    do! presentation.WaitFor("▸ Root analysis · Idle", cancellation.Token)
                                    do! focusByKeyboard "hub:list" "\t"
                                    presentation.Push("\u001b[C")
                                    do! presentation.WaitFor("Child analysis · Idle", cancellation.Token)
                                    do! focusByKeyboard "hub:list" "\t"
                                    presentation.Push("\u001b[B")
                                    do! Task.Delay(20, cancellation.Token)
                                    presentation.Push("\r")

                                    let! childHistory =
                                        expectRequest
                                            reader
                                            writer
                                            presentation
                                            cancellation.Token
                                            "child history"
                                            (function
                                             | HistoryRequest(_, body) when ClientJson.text "session" body = "child-id" ->
                                                 true
                                             | _ -> false)


                                    do!
                                        sendQuery
                                            writer
                                            "history"
                                            (Request.id childHistory)
                                            """{"entries":[]}"""
                                            cancellation.Token

                                    do! presentation.WaitFor("Child analysis", cancellation.Token)
                                    do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                    Expect.isFalse
                                        (presentation.ScreenContains "Describe what you want to do.")
                                        "an existing empty Session does not display new-conversation guidance"

                                    presentation.Push("\u0010status\r")

                                    do! waitKvRow "Title" "Child analysis"
                                    do! waitKvRow "Session" "child-id"
                                    presentation.Push("\u001b")
                                    do! presentation.WaitForAbsent("◇ Status", cancellation.Token)
                                    do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                    do!
                                        send
                                            writer
                                            (ServerFrame.Event(
                                                HostEvent.Message(
                                                    HistoryResponseFixtures.assistant
                                                        "child-id"
                                                        "a1"
                                                        None
                                                        4L
                                                        ""
                                                        [
                                                            HistoryResponseFixtures.call
                                                                "tool-call"
                                                                "demo.inspect"
                                                                "inspection argument marker"
                                                        ]
                                                )
                                            ))
                                            cancellation.Token

                                    do!
                                        send
                                            writer
                                            (ServerFrame.Event(
                                                HostEvent.Task(
                                                    HistoryResponseFixtures.task
                                                        "child-id"
                                                        "t1"
                                                        "tool-call"
                                                        "demo.inspect"
                                                        TaskRunState.Running
                                                )
                                            ))
                                            cancellation.Token

                                    do! presentation.WaitFor("demo.inspect", cancellation.Token)
                                    do! presentation.TabToRegion("conversation", cancellation.Token)
                                    presentation.Push("\r")

                                    // Expanding a call shows formatted arguments alongside its result.
                                    do! presentation.WaitFor("No output is available yet.", cancellation.Token)

                                    Expect.isTrue
                                        (presentation.ScreenContains "Arguments")
                                        "tool expansion labels the arguments"

                                    Expect.isTrue
                                        (presentation.ScreenContains "inspection argument marker")
                                        "tool expansion shows the formatted arguments"

                                    do! presentation.TabToRegion("composer", cancellation.Token)
                                    presentation.Push("\u0010message actions\r")
                                    do! presentation.WaitFor("Copy displayed output", cancellation.Token)
                                    let! scope = presentation.WaitForPanelScope(cancellation.Token)
                                    let key = scope.key "actions"

                                    let! column, row =
                                        presentation.WaitForDisplayed(
                                            key,
                                            (fun node view ->
                                                match node.Element.Node with
                                                | ListBox spec ->
                                                    node.Element.PointerRowKeys
                                                    |> List.tryFindIndex ((=) (Some "details"))
                                                    |> Option.bind (fun index ->
                                                        let row =
                                                            node.Bounds.Y + index - view.ListIndexAt(key, spec, 0)

                                                        let clip = node.Clip
                                                        let column = clip.X

                                                        if clip.Contains(column, row) then
                                                            Some(column + 1, row + 1)
                                                        else
                                                            None)
                                                | _ -> None),
                                            cancellation.Token
                                        )

                                    presentation.ClickAt(column - 1, row - 1)
                                    do! presentation.WaitFor("Copy exact arguments", cancellation.Token)
                                    do! presentation.WaitFor("inspection argument marker", cancellation.Token)

                                    presentation.Push("\u001b")
                                    do! presentation.WaitForAbsent("Copy exact arguments", cancellation.Token)

                                    do! presentation.WaitFor("Expand or collapse", cancellation.Token)
                                    presentation.Push("\u001b")
                                    do! presentation.WaitForAbsent("Expand or collapse", cancellation.Token)

                                    do! presentation.TabToMetric(ComposerControl.Editor.key, cancellation.Token)
                                    presentation.Push("\u0004")

                                    try
                                        do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                                    with :? TimeoutException ->
                                        cancellation.Cancel()

                                        failtestf
                                            "Ctrl+D did not exit the empty child composer. Screen: %s"
                                            presentation.Screen
                                finally
                                    cancellation.Cancel()

                                    if Directory.Exists directory then
                                        Directory.Delete directory
                        }
                ]
        ]
