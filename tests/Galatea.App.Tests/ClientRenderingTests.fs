module Galatea.App.ClientRenderingTests

open System.Collections.Immutable
open System
open System.Threading
open Galatea.App.TerminalInteractionTests
open Galatea.TestSupport
open Expecto
open Galatea.App.TestPaths
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private spanText (spans: Span list) =
    spans |> List.map _.Text |> String.concat ""

let private rowText width (row: TranscriptRow) =
    row.VisibleCells(0, width)
    |> Seq.map (fun (_, cell) -> cell.text)
    |> String.concat ""

let private makeSession
    state
    tokensCharged
    budgetLimit
    (_balance: int64 option)
    estimatedTokens
    windowTokens
    : SessionDetail =
    {
        group_id = None
        session = "sess-01"
        selector = "sess-01"
        title = Some "Alpha task"
        preview = ""
        parent = None
        state = state
        stepping = state = SessionRunState.Running
        binding =
            {
                provider = None
                model = "claude-sonnet"
                reasoning_effort = Some "high"
                tools = []
                permission_mode = SessionPermissionMode.Ask
            }
        todos = None
        question = None
        root = "sess-01"
        profile = None
        workspace = WorkspaceSnapshot.Dir(absolutePath "/project", SnapshotAccess.ReadWrite)
        head = None
        budget_limit = budgetLimit
        revision = 0L
        instance = "inst-1"
        tokens_charged = tokensCharged
        context =
            {
                estimated_tokens = estimatedTokens
                window_tokens = windowTokens
            }
    }

let private makeState (session: SessionDetail) (items: ClientItem list) =
    let workdir = absolutePath "/project"
    let baseState = ClientState.create workdir "main"
    let conversation = baseState.conversations["main"]

    let timeline = ConversationTimeline.mergeHistory items ConversationTimeline.Empty

    { baseState with
        connection = ConnectionState.Connected
        nowMs = 4000L
        turnTimings = Map.ofList [ session.session, { startedMs = 0L; stepStartedMs = 0L } ]
        sessions = SessionIndex.Empty.observe DetailSource.Read session
        conversations =
            baseState.conversations.Add(
                "main",
                ({ conversation with
                    timeline = timeline
                 }
                 |> ConversationState.bind (session.session))
            )
    }

let private toolEntry id action subject outcome body =
    {
        id = id
        kind = TranscriptKind.Tool
        summary =
            {
                parts = [ ActionPart, action; SubjectPart, subject; OutcomePart, outcome ]
            }
        text = body
        readFailed = false
        state = ItemState.Complete
        complete = true
        expanded = false
    }

let private stubRenderer () =
    { new IAvatarRenderer with
        member _.Description = "Stub GPU"
        member _.IsSoftware = false
        member _.ModelHeight = 10.f

        member _.Render(request, _) =
            System.Threading.Tasks.Task.FromResult(RenderedViewport.Frame(new CellFrame(request.Columns, request.Rows)))

        member _.Pan(_, _, _, _, state) = state

        member _.CloseAsync _ =
            System.Threading.Tasks.Task.CompletedTask
    }

let private stubFocusControl () =
    { new IFocusControl with
        member _.FocusNext() = ()
        member _.FocusPrevious() = ()
        member _.FocusVertical _ = ()
        member _.FocusHorizontal _ = ()
        member _.Focus _ = ()
    }

let private renderStageBuffer (avatar: AvatarView) width height (palette: TerminalPalette) =
    let element =
        avatar.RenderBackdrop(width, height, AvatarInteraction.initial, ignore, ignore, palette)

    let buffer = CellBuffer(width, height)

    let bounds =
        {
            X = 0
            Y = 0
            Width = width
            Height = height
        }

    match element.Node with
    | Canvas spec -> spec.Draw(Painter(buffer, bounds, bounds))
    | _ -> failtest "Expected AvatarView.RenderBackdrop to return a Canvas element"

    seq {
        for y in 0 .. height - 1 do
            yield buffer.RowText y
    }
    |> String.concat "\n"

let tests =
    testList
        "client rendering"
        [
            testList
                "unit"
                [
                    testCase "reported backgrounds use the corresponding authored reasoning styles"
                    <| fun () ->
                        for theme, background in
                            [
                                ClientTheme.Dark, (13uy, 17uy, 23uy)
                                ClientTheme.Dark, (104uy, 104uy, 104uy)
                                ClientTheme.Light, (192uy, 192uy, 192uy)
                                ClientTheme.Light, (250uy, 250uy, 250uy)
                            ] do
                            let palette = TerminalTheme.createForBackground (Some background)
                            let authored = TerminalTheme.resolve theme TerminalCapabilities.Unknown

                            for effort in [ "none"; "minimal"; "low"; "medium"; "high"; "xhigh"; "max"; "ultra" ] do
                                Expect.equal
                                    (TerminalTheme.reasoningEffortStyle palette effort)
                                    (TerminalTheme.reasoningEffortStyle authored effort)
                                    effort

                            Expect.equal
                                (TerminalTheme.reasoningEffortStyle palette " XHIGH ")
                                (TerminalTheme.reasoningEffortStyle palette "xhigh")
                                "normalized provider value"

                            Expect.equal
                                (TerminalTheme.reasoningEffortStyle palette "custom")
                                (Style.foreground palette.Foreground)
                                "provider-defined tier"

                    testCase "ANSI-16 output preserves all eight effort tiers regardless of OSC 11"
                    <| fun () ->
                        let tiers = [ "none"; "minimal"; "low"; "medium"; "high"; "xhigh"; "max"; "ultra" ]

                        let ansi =
                            { TerminalTheme.createForBackground None with
                                ColorDepth = Palette16
                            }

                        for background in [ None; Some(18uy, 20uy, 26uy); Some(250uy, 250uy, 250uy) ] do
                            let caps =
                                { TerminalCapabilities.Unknown with
                                    Background = background
                                    Output =
                                        { TerminalCapabilities.Unknown.Output with
                                            ColorDepth = Palette16
                                        }
                                }

                            let palette = TerminalTheme.resolve ClientTheme.Auto caps
                            let canvas = TerminalTheme.createForBackground background

                            Expect.equal
                                palette
                                { ansi with
                                    RecessedWell = canvas.RecessedWell
                                    Scrim = canvas.Scrim
                                }
                                "only stage and scrim colors follow OSC 11"

                            let cells = CellBuffer(tiers.Length, 1)

                            for x, tier in List.indexed tiers do
                                cells.Write(x, 0, "X", TerminalTheme.reasoningEffortStyle palette tier)
                                |> ignore

                            let screen = VirtualTerminal(tiers.Length, 1)

                            screen.Apply(
                                FrameOutput.render
                                    caps.Output
                                    ValueNone
                                    {
                                        Cells = cells
                                        Cursor = ValueNone
                                        CursorColor = Default
                                    }
                            )

                            let pairs =
                                [
                                    for x, tier in List.indexed tiers do
                                        let cell = screen[x, 0]
                                        Expect.equal cell.Text "X" tier
                                        Expect.equal cell.Style (TerminalTheme.reasoningEffortStyle ansi tier) tier
                                        yield cell.Style.Foreground, cell.Style.Attributes
                                ]

                            Expect.equal (List.distinct pairs).Length 8 "distinct emitted slots and attributes"

                    testCase "Selected and hovered list values retain legible tier colors and interaction cues"
                    <| fun () ->
                        let bounds = { X = 0; Y = 0; Width = 20; Height = 3 }
                        let tiers = [ "low"; "medium"; "high"; "xhigh"; "max"; "ultra" ]

                        for background in
                            [
                                Some(18uy, 20uy, 26uy)
                                Some(250uy, 250uy, 250uy)
                                Some(104uy, 104uy, 104uy)
                                Some(119uy, 119uy, 119uy)
                                None
                            ] do
                            let palette = TerminalTheme.createForBackground background
                            let theme = TerminalTheme.theme palette
                            let colors = ResizeArray<Color * Color>()

                            for tier in tiers do
                                let style = TerminalTheme.reasoningEffortStyle palette tier

                                let list =
                                    Ui.listBox
                                        {
                                            Items = [ tier; tier ] |> ImmutableArray.CreateRange
                                            StyledRanges = Map.empty
                                            ValueColumns =
                                                List.replicate 2 (Some(0, ListValueTone.Styled style))
                                                |> ImmutableArray.CreateRange
                                            SectionHeaders = Set.empty
                                            Dividers = Set.empty
                                            ActivateOnClick = true
                                            ActiveWhenUnfocused = false
                                            ViewKey = None
                                            Selected = 0
                                            OnFocus = ignore
                                            OnActivate = ignore
                                        }
                                    |> Ui.key "list"
                                    |> Ui.fixedHeight 2

                                let controls =
                                    Ui.vertical [ list; Ui.inlineButton style tier ignore |> Ui.key "button" ]

                                let tree = UiLayout.arrange UiViewState.Empty "list" controls bounds bounds

                                let hover y =
                                    let buffer = CellBuffer(bounds.Width, bounds.Height)

                                    UiDraw.draw
                                        theme
                                        (UiPrepare.update UiViewState.Empty tree)
                                        "list"
                                        (Collections.Generic.HashSet<Arranged>(HashIdentity.Reference))
                                        (ValueSome(struct (3, y)))
                                        Style.Default
                                        buffer
                                        tree
                                    |> ignore

                                    buffer

                                let buffer = hover 1
                                Expect.equal ((buffer.RowText 1).Trim()) tier "the whole hovered label is visible"

                                for y, row in [ 0, theme.ListSelected; 1, theme.Hover ] do
                                    for x in 2 .. 1 + tier.Length do
                                        let actual = buffer[x, y].Style

                                        if (row.Attributes &&& TextAttributes.Reverse = TextAttributes.Reverse) then
                                            Expect.equal actual row "reverse selection"
                                        else
                                            Expect.equal actual.Background row.Background tier
                                            Expect.equal actual.Attributes (style.Attributes ||| row.Attributes) tier

                                            if
                                                row.Background = Default
                                                || TerminalTheme.contrast style.Foreground row.Background >= 4.5
                                            then
                                                Expect.equal actual.Foreground style.Foreground "preserve readable tier"

                                            if row.Background <> Default then
                                                Expect.isGreaterThanOrEqual
                                                    (TerminalTheme.contrast actual.Foreground row.Background)
                                                    4.5
                                                    tier

                                colors.Add(buffer[2, 0].Style.Foreground, buffer[2, 1].Style.Foreground)
                                let buffer = hover 2
                                Expect.equal buffer[0, 2].Text (string tier[0]) "inline button under pointer"
                                Expect.equal buffer[2, 1].Style style "leaving restores the tier"

                                let inlineHover = buffer[0, 2].Style
                                Expect.equal inlineHover.Background theme.Hover.Background "inline hover background"

                                Expect.equal
                                    inlineHover.Attributes
                                    (style.Attributes ||| TextAttributes.Underline)
                                    "inline hover keeps the tier attributes and adds an underline"

                                if inlineHover.Background = Default then
                                    Expect.equal
                                        inlineHover.Foreground
                                        style.Foreground
                                        "unpainted hover retains tier ink"
                                else
                                    Expect.isGreaterThanOrEqual
                                        (TerminalTheme.contrast inlineHover.Foreground inlineHover.Background)
                                        4.5
                                        "inline hover remains legible"

                            if background = Some(18uy, 20uy, 26uy) || background = Some(250uy, 250uy, 250uy) then
                                for foreground in [ fst; snd ] do
                                    Expect.equal
                                        (colors |> Seq.map foreground |> Seq.distinct |> Seq.length)
                                        tiers.Length
                                        "all six tier hues remain distinct"

                    testCase "Unfocused border titles use muted text and keep hairline edges"
                    <| fun () ->
                        for rgb in [ (18uy, 20uy, 26uy); (250uy, 250uy, 250uy) ] do
                            let palette = TerminalTheme.createForBackground (Some rgb)
                            let theme = TerminalTheme.theme palette
                            let bounds = { X = 0; Y = 0; Width = 18; Height = 3 }

                            let border =
                                Ui.border
                                    {
                                        Style = theme.Border
                                        FocusedStyle = Some theme.Accent
                                        Title = "Claude"
                                    }
                                    Ui.empty

                            let tree = UiLayout.arrange UiViewState.Empty "" border bounds bounds
                            let buffer = CellBuffer(bounds.Width, bounds.Height)

                            UiDraw.draw
                                theme
                                UiViewState.Empty
                                ""
                                (Collections.Generic.HashSet<Arranged>(HashIdentity.Reference))
                                ValueNone
                                Style.Default
                                buffer
                                tree
                            |> ignore

                            Expect.stringContains (buffer.RowText 0) "╭─ Claude " "titled border"
                            Expect.equal buffer[1, 0].Style theme.Border "hairline edge"
                            Expect.equal buffer[3, 0].Style theme.Muted "muted title"
                            let r, g, b = rgb

                            Expect.isGreaterThanOrEqual
                                (TerminalTheme.contrast buffer[3, 0].Style.Foreground (Rgb(r, g, b)))
                                4.5
                                "title contrast"

                    testCase "conversation styles preserve avatar cells and the divider is non-selectable"
                    <| fun () ->
                        let palette = TerminalTheme.avatarPalette
                        let avatarColor = Color.Rgb(32uy, 44uy, 56uy)

                        let bounds =
                            {
                                X = 0
                                Y = 0
                                Width = 70
                                Height = 24
                            }

                        let user =
                            { toolEntry "user" "" "" "" "plain prompt" with
                                kind = TranscriptKind.UserMessage
                                summary = TranscriptSummary.plain ""
                            }

                        let assistant =
                            { user with
                                id = "answer"
                                kind = TranscriptKind.AssistantMessage
                                text = "inline `value`\n\n| header |\n| --- |\n| cell |\n\n```diff\n-old\n+new\n```"
                            }

                        let reader =
                            TranscriptState().SetEntries([ user; assistant ]).Layout(bounds.Width, bounds.Height)

                        let buffer = CellBuffer(bounds.Width, bounds.Height)
                        buffer.Fill(0, 0, bounds.Width, bounds.Height, Style.withBackground avatarColor Style.Default)
                        buffer.CaptureBackdrop()

                        let canvas =
                            ConversationView.elementWithChrome
                                "conversation"
                                palette
                                reader
                                ignore
                                ignore
                                None
                                "⠋"
                                (Some(user.id, Set.empty))
                                false

                        match canvas.Node with
                        | Canvas spec -> spec.Draw(Painter(buffer, bounds, bounds))
                        | _ -> failtest "Expected a canvas"

                        for y, row in Array.indexed reader.VisibleRows do
                            Expect.all
                                [ for x in 0 .. bounds.Width - 1 -> buffer[x, y] ]
                                (fun cell -> cell.Style.Background = avatarColor)
                                "all styles let the stage show through"

                            if row.style = UserDivider then
                                Expect.all
                                    [ for x in 0 .. bounds.Width - 1 -> buffer[x, y] ]
                                    _.NoSelect
                                    "the entire divider is non-selectable"

                        let beam = buffer[0, 1]
                        Expect.equal beam.Text "▐" "the user prefix is restored"
                        Expect.isTrue beam.NoSelect "the prefix is not selectable"

                        let prompt = buffer[2, 1]
                        Expect.equal prompt.Style.Foreground palette.Accent "Rewind keeps a foreground cue"

                    testCase
                        "one-row panel editors and read-only fields keep distinct styles on known and unknown backgrounds"
                    <| fun () ->
                        let state =
                            ClientState.create (absolutePath "/project") "main"
                            |> PanelRouter.openPanel (PanelPage.Search(SearchState.init ()))

                        let native = TerminalTheme.createForBackground None
                        Expect.equal native.Surface Color.Default "unreported backgrounds use the native input surface"

                        let monochrome =
                            { native with
                                Muted = Color.Default
                                Accent = Color.Default
                            }

                        let capabilities = TerminalCapabilities.Unknown

                        let nord16 =
                            TerminalTheme.resolve
                                ClientTheme.Auto
                                { capabilities with
                                    Background = Some(46uy, 52uy, 64uy)
                                    Output =
                                        { capabilities.Output with
                                            ColorDepth = Palette16
                                        }
                                }

                        Expect.equal nord16.Surface Color.Default "16-color wells preserve the OSC 11 background"
                        Expect.equal nord16.SelectionTint Color.Default "16-color selection uses reverse video"

                        for palette in
                            [
                                TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))
                                TerminalTheme.createForBackground (Some(250uy, 248uy, 245uy))
                                nord16
                                native
                                monochrome
                            ] do
                            let frame =
                                {
                                    state = state
                                    panel = state.panel.Value
                                    request = None
                                    palette = palette
                                    width = 60
                                    height = 3
                                    terminalLink = None
                                    dispatch = ignore
                                }

                            let row =
                                PanelWidgets.renderEditorRowWith
                                    false
                                    frame
                                    None
                                    "entry"
                                    false
                                    "Title:"
                                    ""
                                    ((TextEditor "Draft").MoveDocumentEnd().MoveLeft(extend = true))
                                    ignore
                                    ignore

                            let grid =
                                PanelWidgets.kvGrid palette frame.width [ "State", PanelWidgets.plain "Ready" ]

                            let emptyRow =
                                PanelWidgets.renderEditorRowWith
                                    false
                                    frame
                                    None
                                    "empty"
                                    false
                                    ""
                                    "Enter a value"
                                    (TextEditor "")
                                    ignore
                                    ignore

                            let bounds =
                                {
                                    X = 0
                                    Y = 0
                                    Width = frame.width
                                    Height = frame.height
                                }

                            Expect.equal (UiMeasure.height row frame.width) 1 "dense editor occupies one row"

                            let tree =
                                UiLayout.arrange
                                    UiViewState.Empty
                                    ""
                                    (Ui.vertical [ row; grid; emptyRow ])
                                    bounds
                                    bounds

                            let buffer = CellBuffer(frame.width, frame.height)

                            UiDraw.draw
                                (TerminalTheme.theme palette)
                                UiViewState.Empty
                                ""
                                (Collections.Generic.HashSet<Arranged>(HashIdentity.Reference))
                                ValueNone
                                Style.Default
                                buffer
                                tree
                            |> ignore

                            let check y (text: string) foreground background dim =
                                let x = (buffer.RowText y).IndexOf(text, StringComparison.Ordinal)
                                Expect.isGreaterThanOrEqual x 0 text
                                let style = buffer[x, y].Style

                                Expect.equal
                                    (style.Foreground,
                                     style.Background,
                                     (style.Attributes &&& TextAttributes.Dim = TextAttributes.Dim))
                                    (foreground, background, dim)
                                    text

                            check 0 "Title" palette.Muted Color.Default (palette.Muted = Color.Default)
                            check 0 "▸" palette.Accent palette.Surface false
                            check 0 "Draft" palette.Foreground palette.Surface false
                            let selectedX = (buffer.RowText 0).IndexOf("Draft", StringComparison.Ordinal) + 4

                            Expect.equal
                                buffer[selectedX, 0].Style
                                (TerminalTheme.theme palette).Selected
                                "selection remains visible inside the input"

                            check 1 "State" palette.Muted Color.Default (palette.Muted = Color.Default)
                            check 1 "Ready" palette.Foreground Color.Default false

                            check
                                2
                                "Enter a value"
                                (TerminalTheme.theme palette).Placeholder.Foreground
                                palette.Surface
                                (palette = monochrome)

                    testCase "only one active block receives the spinner and settlement swaps it in place"
                    <| fun () ->
                        let palette = TerminalTheme.createForBackground None

                        let bounds =
                            {
                                X = 0
                                Y = 0
                                Width = 70
                                Height = 20
                            }

                        let reasoning =
                            { toolEntry "think" "Reasoning" "" "" "one\ntwo\nthree\nfour" with
                                kind = TranscriptKind.Reasoning
                                state = ItemState.Streaming
                            }

                        let call =
                            { toolEntry "call" "Run" "" "" "one\ntwo\nthree\nfour" with
                                state = ItemState.Running
                            }

                        let draw reader =
                            let buffer = CellBuffer(bounds.Width, bounds.Height)

                            let view =
                                ConversationView.elementWithChrome
                                    "conversation"
                                    palette
                                    reader
                                    ignore
                                    ignore
                                    None
                                    "⠙"
                                    None
                                    false

                            match view.Node with
                            | Canvas spec -> spec.Draw(Painter(buffer, bounds, bounds))
                            | _ -> failtest "Expected a canvas"

                            [ for y in 0 .. bounds.Height - 1 -> buffer.RowText y ]

                        let reader =
                            TranscriptState().SetEntries([ reasoning; call ]).Layout(bounds.Width, bounds.Height)

                        let live = draw reader

                        Expect.equal
                            (live |> List.sumBy (Seq.filter ((=) '⠙') >> Seq.length))
                            1
                            "one of two active blocks animates"

                        Expect.stringContains live[2] "⠙ Run" "the latest active block owns the pulse"
                        let noFollow = draw (reader.PauseFollowing())

                        Expect.all
                            noFollow
                            (fun row -> not (row.Contains "⠙"))
                            "scrolled activity belongs to the horizon"

                        let settled =
                            reader.SetEntries
                                [
                                    { reasoning with
                                        state = ItemState.Complete
                                    }
                                    { call with state = ItemState.Complete }
                                ]

                        let complete = draw settled

                        Expect.equal
                            (complete[2].TrimEnd())
                            (live[2].Replace("⠙", "▸").TrimEnd() + " ✓")
                            "the completed title replaces the spinner and shows success"

                        Expect.isTrue (complete[3].Trim() = "") "settlement adds no output rows"

                    testCase "expanded tool previews render highlighted unified diff lines"
                    <| fun () ->
                        let session = makeSession SessionRunState.Idle 0L None None None 100_000L
                        let call = HistoryResponseFixtures.call "call" "custom" "{}"

                        let assistant =
                            HistoryResponseFixtures.assistant session.session "write-turn" None 1L "" [ call ]

                        let outcome =
                            { HistoryResponseFixtures.outcome OutcomeKind.Returned "Updated" with
                                diff =
                                    Some
                                        {
                                            text = "--- a/a\n+++ b/a\n@@ -1,1 +1,1 @@\n-old\n+new\n"
                                            complete = true
                                        }
                            }

                        let finished =
                            HistoryResponseFixtures.finished
                                session.session
                                "result"
                                (Some "write-turn")
                                2L
                                "call"
                                outcome

                        let apply notification state =
                            ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

                        let next =
                            ClientState.create
                                (WorkspaceSnapshot.directory session.workspace |> Option.get)
                                session.selector
                            |> apply (ServerFrame.Event(HostEvent.Session session))
                            |> apply (ServerFrame.Event(HostEvent.Message assistant))
                            |> apply (ServerFrame.Event(HostEvent.Message finished))

                        let item = $"call:%s{assistant.id}/%s{call.id}"

                        let expanded, _ =
                            ClientTransition.update 0L (ClientEvent.Act(ClientAction.ToggleDetails item)) next

                        let rows = (expanded.interaction.reader expanded.readerKey).Layout(100, 24).Rows

                        for line, token in
                            [ "-old", TokenKind.Removed; "+new", TokenKind.Added; "@@ -1", TokenKind.Hunk ] do
                            let row =
                                rows
                                |> Array.find (fun row -> row.text.Contains(line, StringComparison.Ordinal))

                            Expect.equal row.style TranscriptStyle.Code "rendered as code"
                            Expect.equal row.FirstToken (Some token) "diff syntax token determines the color"

                    testCase "attention fires only for live transitions outside the focused Session"
                    <| fun () ->
                        let running = makeSession SessionRunState.Running 0L None None None 100_000L

                        let idle =
                            { running with
                                state = SessionRunState.Idle
                                stepping = false
                            }

                        let notify session state =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                state

                        let attention effects =
                            effects
                            |> List.choose (function
                                | ClientEffect.NotifyAttention message -> Some message
                                | _ -> None)

                        let blank =
                            ClientState.create
                                (WorkspaceSnapshot.directory running.workspace |> Option.get)
                                running.selector

                        let unfocused, _ =
                            ClientTransition.update 0L (ClientEvent.TerminalFocusChanged false) blank

                        let baseline, initial = notify running unfocused
                        Expect.isEmpty (attention initial) "first snapshot establishes a baseline"

                        let elapsed = ClientTransition.update 5000L ClientEvent.Tick baseline |> fst

                        let _, finish = notify idle elapsed

                        Expect.equal
                            (attention finish)
                            [ "Galatea: finished (Alpha task)" ]
                            "blurred active Session finishes"

                        let waiting =
                            { running with
                                question =
                                    Some
                                        {
                                            id = "one"
                                            kind = QuestionKind.Approval
                                            text = "Approve?"
                                            options = []
                                        }
                            }

                        let waitingState, asked = notify waiting baseline
                        Expect.equal (attention asked) [ "Galatea: waiting for input (Alpha task)" ] "new approval"
                        Expect.isEmpty (attention (notify waiting waitingState |> snd)) "a duplicate snapshot is silent"

                        Expect.isEmpty
                            (attention (notify waiting unfocused |> snd))
                            "hydrating an open question is silent"

                        let focused, _ = notify running blank
                        Expect.isEmpty (attention (notify idle focused |> snd)) "viewing the active Session is silent"

                        let background, _ =
                            ClientTransition.update 0L (ClientEvent.Act(ClientAction.NewSession "other")) focused

                        Expect.equal background.active (ActiveSurface.Session "other") "another Session is selected"

                        Expect.isEmpty
                            (attention (notify waiting background |> snd))
                            "a focused terminal stays silent across surfaces"

                        let off =
                            { background with
                                preferences =
                                    { background.preferences with
                                        notifications = NotificationMode.Off
                                    }
                            }

                        Expect.isEmpty (attention (notify waiting off |> snd)) "Off suppresses attention"

                        let reconnected, _ = ClientTransition.update 0L ClientEvent.Reconnected baseline
                        Expect.isEmpty (attention (notify idle reconnected |> snd)) "reconnect hydration is silent"

                    testCase "zero-width transcript glyphs display as one column and retain their source"
                    <| fun () ->
                        for glyph in [ "\u200b"; "\ufeff"; "\u200d"; "\u0301" ] do
                            let entry =
                                {
                                    id = "zero-width"
                                    kind = TranscriptKind.AssistantMessage
                                    summary = TranscriptSummary.plain glyph
                                    text = glyph
                                    readFailed = false
                                    state = ItemState.Complete
                                    complete = true
                                    expanded = true
                                }

                            let cell =
                                (TranscriptMarkdown.prepareEntry None entry).tail[0].cells |> Array.exactlyOne

                            let literal = TranscriptMarkdown.clusters glyph 0 |> Array.exactlyOne
                            let summary = TranscriptSummaryLayout.summaryGlyphs 80 "" entry |> Array.exactlyOne

                            for cell in [ cell; literal; summary ] do
                                Expect.equal (cell.text, cell.width, cell.copyText) (" ", 1, glyph) glyph

                    testCase
                        "streaming Markdown reuses completed lines and matches a fresh parse after appends and edits"
                    <| fun () ->
                        let opening =
                            "First **paragraph**.\n\n[site](https://example.com)\n\n> Quote\n\n- item\n\n"

                        let fence = "```fsharp\nlet a = 1\n"
                        let table = "| name | value |\n| --- | --- |\n| a | b |\n"

                        let revisions =
                            [
                                opening + fence
                                opening + fence + "```\n\n" + table
                                opening + fence + "```\n\n" + table + "\nSecond paragraph\n\nThird line\n"
                                opening
                                + fence
                                + "```\n\n"
                                + table
                                + "\nSecond paragraph\n\nThird line\ncontinued"
                                opening + "Changed heading\n===\n\n" + table
                                opening + "A [label].\n\nAnother paragraph\n\n"
                                opening + "A [label].\n\nAnother paragraph\n\n[label]: https://example.com\n"
                            ]

                        for kind in [ TranscriptKind.AssistantMessage; TranscriptKind.Reasoning ] do
                            let mutable cached = None
                            let mutable reader = TranscriptState()
                            let mutable reused = false

                            let allLines (prepared: PreparedTranscriptLines) =
                                List.rev (prepared.tail :: prepared.finalized) |> Array.concat

                            let visible (state: TranscriptState) =
                                state.VisibleRows
                                |> Array.map (fun row ->
                                    row.style,
                                    row.sourceStart,
                                    row.sourceEnd,
                                    row.hardBreakAfter,
                                    (row.VisibleCells(0, 80) |> Seq.toArray))

                            for text in revisions do
                                let entry =
                                    {
                                        id = "stream"
                                        kind = kind
                                        summary = TranscriptSummary.plain ""
                                        text = text
                                        readFailed = false
                                        state = ItemState.Streaming
                                        complete = false
                                        expanded = true
                                    }

                                let next = TranscriptMarkdown.prepareEntry cached entry

                                cached
                                |> Option.iter (fun (_, old) ->
                                    reused <-
                                        reused
                                        || (old.finalized
                                            |> List.exists (fun previous ->
                                                next.finalized
                                                |> List.exists (fun current -> obj.ReferenceEquals(previous, current)))))

                                Expect.equal
                                    (allLines next)
                                    (allLines (TranscriptMarkdown.prepareEntry None entry))
                                    "cells and source spans"

                                reader <- reader.SetEntries([ entry ]).Layout(37, 100)
                                let full = TranscriptState().SetEntries([ entry ]).Layout(37, 100)

                                Expect.equal
                                    (visible reader)
                                    (visible full)
                                    "wrapped rows preserve rendering and selection coordinates"

                                cached <- Some(entry, next)

                            Expect.isTrue reused "completed Markdown chunks are retained"
                    testCase "Markdown decorations and formulas draw with semantic terminal palette roles"
                    <| fun () ->
                        let palette = TerminalTheme.createForBackground None

                        let item id kind text =
                            {
                                id = id
                                kind = kind
                                summary = TranscriptSummary.plain ""
                                text = text
                                readFailed = false
                                state = ItemState.Complete
                                complete = true
                                expanded = true
                            }

                        let alerts =
                            [
                                AlertKind.Note, "NOTE", palette.AlertNote
                                AlertKind.Tip, "TIP", palette.AlertTip
                                AlertKind.Important, "IMPORTANT", palette.AlertImportant
                                AlertKind.Warning, "WARNING", palette.AlertWarning
                                AlertKind.Caution, "CAUTION", palette.AlertCaution
                            ]

                        let assistant =
                            item
                                "assistant"
                                AssistantMessage
                                "---\n\n- [ ] open\n- [x] done\n\nInline $x_2$\n\n$$ y_3 $$"

                        let reasoning =
                            item "reasoning" Reasoning "Inline $x_2$\n\n$$ y_3 $$\n\n> [!WARNING]\n> Body [link](/url)"

                        let tool = item "tool" Tool "> [!TIP]\n> Body"
                        let math = item "empty-math-line" AssistantMessage "$$\nx^2\n\ny^2\n$$"
                        let emptyOffset = "$$\nx^2\n".Length

                        let entries =
                            (alerts
                             |> List.map (fun (_, marker, _) ->
                                 item marker AssistantMessage ("> [!" + marker + "]\n> Body")))
                            @ [ assistant; reasoning; tool; math ]

                        let bounds =
                            {
                                X = 0
                                Y = 0
                                Width = 80
                                Height = 40
                            }

                        let reader =
                            TranscriptState()
                                .SetEntries(entries)
                                .Layout(bounds.Width, bounds.Height)
                                .SetCursor(
                                    TranscriptPosition.Text
                                        {
                                            entryId = math.id
                                            offset = emptyOffset
                                        }
                                )

                        let renderBuffer palette rewind =
                            let element =
                                ConversationView.elementWithChrome
                                    "markdown"
                                    palette
                                    reader
                                    ignore
                                    ignore
                                    None
                                    "⠋"
                                    rewind
                                    false

                            let buffer = CellBuffer(bounds.Width, bounds.Height)

                            match element.Node with
                            | Canvas spec -> spec.Draw(Painter(buffer, bounds, bounds))
                            | _ -> failtest "Expected a conversation canvas"

                            buffer

                        let render palette rewind =
                            let buffer = renderBuffer palette rewind

                            fun id style matches ->
                                reader.VisibleRows
                                |> Array.indexed
                                |> Array.pick (fun (y, row) ->
                                    if row.entryId = id && row.style = style then
                                        row.VisibleCells(0, bounds.Width)
                                        |> Seq.tryPick (fun (x, cell) ->
                                            if matches cell then Some buffer[x, y] else None)
                                    else
                                        None)

                        let displayed = render palette None
                        let glyph text (cell: TranscriptCell) = cell.text = text
                        let source (cell: TranscriptCell) = cell.sourceStart >= 0

                        for kind, marker, color in alerts do
                            let header = displayed marker (AlertHeader kind) source
                            let body = displayed marker (AlertBody kind) source
                            let headerRail = displayed marker (AlertHeader kind) (glyph "▎")
                            let bodyRail = displayed marker (AlertBody kind) (glyph "▎")
                            Expect.equal header.Style.Foreground color marker

                            Expect.isTrue
                                ((header.Style.Attributes &&& TextAttributes.Bold = TextAttributes.Bold))
                                marker

                            Expect.equal (headerRail.Style.Foreground, bodyRail.Style.Foreground) (color, color) marker
                            Expect.equal body.Style.Foreground palette.Foreground marker

                        let foreground id style matches =
                            (displayed id style matches).Style.Foreground

                        Expect.equal (foreground "assistant" Rule (glyph "─")) palette.Hairline "rule"
                        Expect.equal (foreground "assistant" Prose (glyph "☐")) palette.Muted "unchecked"
                        Expect.equal (foreground "assistant" Prose (glyph "☑")) palette.Added "checked"
                        Expect.equal (foreground "assistant" Prose (glyph "₂")) palette.TypeName "inline math"

                        Expect.equal
                            (foreground "assistant" TranscriptStyle.Math (glyph "₃"))
                            palette.TypeName
                            "block math"

                        Expect.equal (foreground "reasoning" Prose (glyph "₂")) palette.Muted "reasoning inline math"

                        Expect.equal
                            (foreground "reasoning" TranscriptStyle.Math (glyph "₃"))
                            palette.Muted
                            "reasoning block math"

                        Expect.equal
                            (foreground "reasoning" (AlertBody AlertKind.Warning) source)
                            palette.Muted
                            "reasoning alert body"

                        Expect.equal
                            (foreground "reasoning" (AlertHeader AlertKind.Warning) source)
                            palette.Muted
                            "reasoning alert header"

                        Expect.equal
                            (foreground "reasoning" (AlertBody AlertKind.Warning) (fun cell -> cell.link = "/url"))
                            palette.Link
                            "reasoning alert links retain their link color"

                        let buffer = renderBuffer palette None

                        for id, style, spine, railColor in
                            [
                                "reasoning", AlertHeader AlertKind.Warning, "┆ ", palette.Muted
                                "reasoning", AlertBody AlertKind.Warning, "┆ ", palette.Muted
                                "tool", AlertHeader AlertKind.Tip, "┆ ", palette.AlertTip
                                "tool", AlertBody AlertKind.Tip, "┆ ", palette.AlertTip
                            ] do
                            let y =
                                reader.VisibleRows
                                |> Array.findIndex (fun row -> row.entryId = id && row.style = style)

                            let prefix =
                                [|
                                    for x = 0 to 3 do
                                        buffer[x, y]
                                |]

                            Expect.equal (prefix |> Array.map _.Text |> String.concat "") (spine + "▎ ") id

                            Expect.equal
                                (prefix |> Array.map (fun cell -> cell.Style.Foreground))
                                (Array.append (Array.replicate 2 palette.Hairline) (Array.replicate 2 railColor))
                                id

                        let emptyY =
                            reader.VisibleRows
                            |> Array.findIndex (fun row ->
                                row.entryId = math.id
                                && row.style = TranscriptStyle.Math
                                && row.sourceStart = emptyOffset)

                        let cursors =
                            [
                                for x = 0 to bounds.Width - 1 do
                                    if
                                        (buffer[x, emptyY].Style.Attributes &&& TextAttributes.Reverse =
                                            TextAttributes.Reverse)
                                    then
                                        yield x
                            ]

                        Expect.equal
                            cursors
                            [ reader.VisibleRows[emptyY].DisplayWidth ]
                            "an empty formula has one cursor"

                        let ghosted = render palette (Some("NOTE", Set.ofList [ "assistant"; "WARNING" ]))

                        Expect.equal
                            (ghosted "assistant" Prose (glyph "₂")).Style.Foreground
                            palette.Muted
                            "ghosted inline math"

                        Expect.equal
                            (ghosted "assistant" TranscriptStyle.Math (glyph "₃")).Style.Foreground
                            palette.Muted
                            "ghosted block math"

                        Expect.equal
                            (ghosted "WARNING" (AlertBody AlertKind.Warning) source).Style.Foreground
                            palette.Muted
                            "ghosted alert body"

                        let ghostedRail = ghosted "WARNING" (AlertHeader AlertKind.Warning) (glyph "▎")
                        Expect.equal ghostedRail.Style.Foreground palette.Muted "ghosted alert rail"

                        Expect.isTrue
                            ((ghostedRail.Style.Attributes &&& TextAttributes.Dim = TextAttributes.Dim))
                            "ghosted rail remains dimmed"

                        let fallback =
                            render
                                { palette with
                                    TypeName = Color.Default
                                }
                                None

                        Expect.equal
                            (fallback "assistant" Prose (glyph "₂")).Style.Foreground
                            palette.Foreground
                            "inline fallback"

                        Expect.equal
                            (fallback "assistant" TranscriptStyle.Math (glyph "₃")).Style.Foreground
                            palette.Foreground
                            "block fallback"
                ]
            testList
                "integration"
                [
                    testCaseTask "arranged conversation draws the committed Markdown layout with an activity tip"
                    <| fun () ->
                        task {
                            let palette = TerminalTheme.createForBackground None
                            let key = ReaderKey.Conversation "main"
                            let initial = ClientState.create "/project" "main"

                            let source text =
                                TranscriptState().SetEntries
                                    [
                                        {
                                            id = "reply"
                                            kind = TranscriptKind.AssistantMessage
                                            summary = TranscriptSummary.plain ""
                                            text = text
                                            readFailed = false
                                            state = ItemState.Complete
                                            complete = true
                                            expanded = true
                                        }
                                    ]

                            let reason =
                                { toolEntry "reason" "Thinking" "" "" (String.replicate 18 "trace\n") with
                                    kind = Reasoning
                                    state = ItemState.Streaming
                                    complete = false
                                    expanded = true
                                }

                            let message = (source "**Prepared source**").Entries |> List.exactlyOne
                            let dirty = TranscriptState().SetEntries [ reason; message ]

                            let mutable current =
                                initial |> ClientTransition.commitReaders (Map.ofList [ key, dirty ])

                            let mutable arranged = Rect.Empty
                            let presentation = TestPresentation(80, 10)
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                            let view () =
                                ConversationView.elementWithChrome
                                    "conversation"
                                    palette
                                    (current.interaction.reader key)
                                    ignore
                                    ignore
                                    (Some [ Ui.span "⠋ Activity tip" Style.Default ])
                                    "⠋"
                                    None
                                    false
                                |> Ui.fill

                            let layoutPrepared (bounds: string -> Rect option) =
                                arranged <- (bounds "conversation").Value

                                let readers = Map.ofList [ key, dirty ]

                                current <-
                                    current
                                    |> ClientTransition.commitReaders readers
                                    |> ClientPresentation.prepareReaderLayouts
                                        (fun bounds reader ->
                                            (ConversationView.layout false true bounds.Width bounds.Height reader)
                                                .reader)
                                        (Set.singleton key)
                                        bounds

                            let app =
                                UiApp(
                                    presentation.Device,
                                    (fun () ->
                                        { UiFrame.Plain(view ()) with
                                            LayoutPrepared = layoutPrepared
                                        }),
                                    frameCommitted = presentation.CommitFrame
                                )

                            presentation.Attach app
                            let running = app.RunAsync timeout.Token

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! presentation.WaitFor("Prepared source", timeout.Token)
                                            do! presentation.WaitFor("Activity tip", timeout.Token)
                                            let reader = current.interaction.reader key
                                            let pulses = presentation.Screen |> Seq.filter ((=) '⠋') |> Seq.length

                                            Expect.equal
                                                pulses
                                                1
                                                "the hidden activity title leaves the tip with the only pulse"

                                            Expect.isTrue
                                                (obj.ReferenceEquals(
                                                    reader,
                                                    reader.Layout(arranged.Width, arranged.Height - 1)
                                                ))
                                                "Draw receives the cached layout with the tip row reserved"

                                            Expect.isFalse
                                                (presentation.Screen.Contains "Unprepared source")
                                                "Draw reads the committed state"
                                        })
                                    (fun () -> stopView app running)
                        }
                ]
            testList
                "unit"
                [
                    testCase "native-background surface hierarchy contrast SelectionTint and CellBuffer Dim"
                    <| fun () ->
                        let cases =
                            [
                                "Auto dark", Some(18uy, 20uy, 26uy)
                                "Auto nord-dark", Some(46uy, 52uy, 64uy)
                                "Auto light", Some(248uy, 249uy, 250uy)
                            ]

                        for label, bg in cases do
                            let palette = TerminalTheme.createForBackground bg

                            let canvasBg =
                                if palette.Background = Color.Default then
                                    palette.Scrim
                                else
                                    palette.Background

                            Expect.equal
                                palette.Background
                                Color.Default
                                (sprintf "%s keeps main canvas and drawers on native terminal background" label)

                            Expect.notEqual canvasBg palette.RecessedWell (sprintf "%s has distinct RecessedWell" label)

                            Expect.notEqual canvasBg palette.Surface (sprintf "%s has distinct Surface" label)

                            Expect.notEqual
                                palette.Accent
                                palette.Foreground
                                (sprintf "%s distinguishes Accent from Foreground" label)

                            Expect.notEqual
                                palette.SecondaryAccent
                                palette.Foreground
                                (sprintf "%s distinguishes SecondaryAccent from Foreground" label)

                            Expect.notEqual
                                palette.Muted
                                palette.Foreground
                                (sprintf "%s distinguishes Muted from Foreground" label)

                            let selectedKeyword =
                                TerminalTheme.selectionStyle palette (TerminalTheme.foreground palette.Keyword)

                            Expect.isFalse
                                ((selectedKeyword.Attributes &&& TextAttributes.Reverse = TextAttributes.Reverse))
                                (sprintf "%s selection uses translucent wash instead of reverse-video" label)

                        let buffer = CellBuffer(4, 1)

                        let rgbStyle =
                            { Style.Default with
                                Foreground = Rgb(220uy, 230uy, 240uy)
                                Background = Rgb(30uy, 35uy, 45uy)
                            }

                        buffer.Write(0, 0, "A", rgbStyle) |> ignore
                        buffer.Write(1, 0, "B", Style.Default) |> ignore
                        buffer.Dim(Rgb(8uy, 10uy, 14uy), 0.52)

                        Expect.notEqual
                            buffer[0, 0].Style.Foreground
                            (Rgb(220uy, 230uy, 240uy))
                            "CellBuffer.Dim blends true-color foregrounds toward scrim tint"

                        Expect.notEqual
                            buffer[0, 0].Style.Background
                            (Rgb(30uy, 35uy, 45uy))
                            "CellBuffer.Dim blends true-color backgrounds toward scrim tint"

                        Expect.isTrue
                            ((buffer[1, 0].Style.Attributes &&& TextAttributes.Dim = TextAttributes.Dim))
                            "CellBuffer.Dim marks Default/Indexed cells with TextAttributes.Dim"

                    testCase "horizon gauge, context badges, and token budgets"
                    <| fun () ->
                        let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                        let idleZero =
                            makeState (makeSession SessionRunState.Idle 0L None (Some 500000L) (Some 850L) 1000L) []

                        let horizon = BottomChrome.horizonSpans palette 96 0 idleZero |> spanText

                        Expect.stringContains
                            (ClientChrome.identity 80 idleZero)
                            "Alpha task"
                            "Session identity remains available outside telemetry"

                        Expect.stringContains
                            (BottomChrome.supporting 80 idleZero).context
                            "project"
                            "footer displays workspace folder"

                        Expect.isFalse
                            (horizon.Contains("Idle", StringComparison.OrdinalIgnoreCase))
                            "horizon is silent when idle"

                        Expect.stringContains horizon "85%" "horizon renders context gauge percentage"

                        Expect.isFalse
                            (horizon.Contains "╫")
                            "the track ends at the compaction point, so it has no separate tick"

                        Expect.stringContains horizon "claude-sonnet" "horizon displays active model"
                        Expect.stringContains horizon "high" "horizon displays reasoning effort"

                        let childSession =
                            { makeSession SessionRunState.Running 0L None None None 1000L with
                                session = "child-01"
                                selector = "child-01"
                                title = Some "Verifier"
                                parent = Some "sess-01"
                            }

                        let withSubagent =
                            { idleZero with
                                sessions = idleZero.sessions.observe DetailSource.Read (childSession)
                            }

                        Expect.stringContains
                            (BottomChrome.horizonSpans palette 120 0 withSubagent |> spanText)
                            "◈ 1 subagent"
                            "horizon surfaces active child Session count"

                        Expect.isFalse
                            (horizon.Contains("0 tok", StringComparison.Ordinal))
                            "zero unbudgeted tokens stay silent"

                        Expect.isFalse
                            (horizon.Contains("$", StringComparison.Ordinal))
                            "horizon emits no USD despite balance"

                        let metered =
                            makeState
                                (makeSession
                                    SessionRunState.Running
                                    1240L
                                    (Some 50000L)
                                    (Some 500000L)
                                    (Some 850L)
                                    1000L)
                                []

                        let meteredHorizon = BottomChrome.horizonSpans palette 96 1 metered |> spanText

                        Expect.stringContains
                            meteredHorizon
                            "850/1.0k"
                            "horizon formats estimated context and its window"

                        Expect.stringContains
                            meteredHorizon
                            " · 1.2k/50k tok"
                            "horizon still surfaces the configured budget"

                        Expect.isFalse
                            (meteredHorizon.Contains("$", StringComparison.Ordinal))
                            "metered horizon omits currency"

                        Expect.isFalse (meteredHorizon.Contains "⠙") "following horizon has no spinner"

                        // The host's head is a message this client has not read and no read is pending.
                        let historyGap =
                            makeState
                                { makeSession SessionRunState.Idle 0L None None (Some 100L) 1000L with
                                    head = Some "unread"
                                }
                                []

                        let gapHorizon = BottomChrome.horizonSpans palette 96 0 historyGap |> spanText
                        Expect.stringContains gapHorizon "History gap" "horizon shows history sync gap badge"

                        Expect.stringContains
                            (BottomChrome.supporting 80 idleZero).hints
                            "? keys"
                            "datum advertises the inline shortcut tray"

                    testCase "Selected list labels meet 4.5:1 on reported backgrounds"
                    <| fun () ->
                        for background in
                            [
                                (18uy, 20uy, 26uy)
                                (250uy, 250uy, 250uy)
                                (192uy, 192uy, 192uy)
                                (104uy, 104uy, 104uy)
                            ] do
                            let palette = TerminalTheme.createForBackground (Some background)
                            let selected = (TerminalTheme.theme palette).ListSelected

                            Expect.isGreaterThanOrEqual
                                (TerminalTheme.contrast selected.Foreground selected.Background)
                                4.5
                                "selected label"

                            if TerminalTheme.contrast palette.Foreground selected.Background >= 4.5 then
                                Expect.equal selected.Foreground palette.Foreground "preserve a readable foreground"

                    testCase "Welcome model line and horizon respect a draft's cleared effort"
                    <| fun () ->
                        let defaults = SettingsFixtures.defaults

                        let saved =
                            { defaults.saved.Value with
                                reasoning_effort = Some "high"
                            }

                        let state =
                            { ClientState.create "/project" "draft" with
                                conversationDefaults = Some { defaults with saved = Some saved }
                            }

                        let state =
                            ClientConversations.change
                                "draft"
                                (fun _ ->
                                    ClientConversations.fresh "/project"
                                    |> ConversationState.editDraft (fun draft -> { draft with model = Some "gpt-4o" })
                                    |> ConversationState.editDraft (fun draft -> { draft with effort = Change.Clear }))
                                state

                        let palette = TerminalTheme.createForBackground None
                        let buffer, _ = ClientConfigTestFixture.drawFrame palette 100 36 ignore state
                        let screen = Array.init buffer.Height buffer.RowText |> String.concat "\n"

                        Expect.stringContains
                            screen
                            ("gpt-4o · " + (ClientState.permissionMode None state).key)
                            "welcome line"

                        let horizon = BottomChrome.horizonSpans palette 100 0 state |> spanText
                        Expect.stringContains horizon "gpt-4o" "horizon model"

                        for text in [ screen; horizon ] do
                            Expect.isFalse (text.Contains "high") "saved effort stays cleared"

                    testCase "Welcome model line and horizon paint the same effort on the same frame"
                    <| fun () ->
                        let model = "gpt-6.2-astra"

                        for background in [ Some(18uy, 20uy, 26uy); Some(250uy, 250uy, 250uy); None ] do
                            let palette = TerminalTheme.createForBackground background

                            for effort in [ "ultra"; "   " ] do
                                let state =
                                    ClientState.create "/project" "draft"
                                    |> ClientConversations.change "draft" (fun view ->
                                        view
                                        |> ConversationState.editDraft (fun draft -> { draft with model = Some model })
                                        |> ConversationState.editDraft (fun draft ->
                                            { draft with
                                                effort = Change.Set effort
                                            }))

                                let buffer, _ =
                                    Galatea.App.ClientConfigTestFixture.drawFrame palette 100 36 ignore state

                                let rows = Array.init buffer.Height buffer.RowText
                                let mode = (ClientState.permissionMode None state).key
                                let showEffort = not (String.IsNullOrWhiteSpace effort)

                                let expected =
                                    if showEffort then
                                        model + " · " + effort + " · " + mode
                                    else
                                        model + " · " + mode

                                let y = rows |> Array.findIndex (fun row -> row.Contains expected)
                                let x = rows[y].IndexOf(model, StringComparison.Ordinal)
                                Expect.equal buffer[x, y].Style.Foreground palette.Foreground "model"
                                Expect.equal buffer[x + model.Length + 1, y].Style.Foreground palette.Muted "separator"

                                Expect.equal
                                    buffer[x + expected.Length - 1, y].Style.Foreground
                                    palette.Foreground
                                    "mode"

                                if showEffort then
                                    let tier = TerminalTheme.reasoningEffortStyle palette effort
                                    let horizon = rows |> Array.findIndexBack (fun row -> row.Contains effort)
                                    Expect.isGreaterThan horizon y "horizon below the hero"

                                    for i in 0 .. effort.Length - 1 do
                                        Expect.equal buffer[x + model.Length + 3 + i, y].Style tier "welcome effort"

                                        Expect.equal
                                            buffer[rows[horizon].IndexOf(effort, StringComparison.Ordinal) + i, horizon]
                                                .Style
                                            tier
                                            "horizon effort"

                    testCase "horizon fits full or compact effort with its tier style and omits blank segments"
                    <| fun () ->
                        let palette = TerminalTheme.createForBackground None
                        let session = makeSession SessionRunState.Idle 0L None None None 1000L

                        let horizon effort width =
                            let snapshot =
                                { session with
                                    title = None
                                    binding =
                                        { session.binding with
                                            model = "m"
                                            reasoning_effort = effort
                                        }
                                }

                            BottomChrome.horizonSpans palette width 0 (makeState snapshot [])

                        for effort in [ None; Some ""; Some "   " ] do
                            let text = horizon effort 96 |> spanText
                            Expect.isFalse (text.Contains "high") "previous tier is absent"
                            Expect.equal (text.TrimStart('─').Trim()) "m" "no empty segment or dangling separator"

                        for tier, compact in [ "minimal", "min"; "medium", "med"; "xhigh", "xh" ] do
                            let style = TerminalTheme.reasoningEffortStyle palette tier

                            if tier = "xhigh" then
                                Expect.isTrue
                                    ((style.Attributes &&& TextAttributes.Bold = TextAttributes.Bold))
                                    "ANSI xhigh carries bold"

                            // Two margins, the one-cell model, and its three-cell separator.
                            for room, expected in
                                [
                                    tier.Length, Some tier
                                    tier.Length - 1, Some compact
                                    compact.Length, Some compact
                                    compact.Length - 1, None
                                ] do
                                let spans = horizon (Some tier) (6 + room)
                                let text = (spanText spans).TrimStart('─').Trim()

                                match expected with
                                | None -> Expect.equal text "m" "no room for a tier or separator"
                                | Some label ->
                                    Expect.equal text ("m · " + label) "first label that fits"
                                    Expect.equal (spans |> List.find (fun span -> span.Text = label)).Style style label

                    testCase "backdrop diagnostics and hidden-stage hints use the configured dim"
                    <| fun () ->
                        let palette = TerminalTheme.createForBackground (Some(10uy, 15uy, 21uy))

                        let bounds =
                            {
                                X = 0
                                Y = 0
                                Width = 80
                                Height = 24
                            }

                        let bright = Rgb(250uy, 240uy, 230uy)

                        let inputs: TerminalClientView.FrameInputs =
                            {
                                columns = bounds.Width
                                lines = bounds.Height
                                palette = palette
                                pulse = 0
                                dispatch = ignore
                                terminalLink = None
                                nextCompanionCharacter = None
                                renderAvatar =
                                    Some(fun _ _ _ ->
                                        let character =
                                            Ui.canvas
                                                {
                                                    Measure = fun _ -> bounds.Height
                                                    Focusable = false
                                                    Draw =
                                                        fun painter ->
                                                            painter.FillAll(Style.withBackground bright Style.Default)
                                                }
                                            |> Ui.fill

                                        Some(
                                            character,
                                            Some(Ui.text "Diagnostics" |> Ui.fixedWidth 12 |> Ui.fixedHeight 2)
                                        ))
                            }

                        let render stage dim hidden occupied =
                            let initial = ClientState.create "/project" "main"

                            let initial =
                                if occupied then
                                    let state, _ =
                                        ClientTransition.update
                                            0L
                                            (ClientEvent.Act ClientAction.ToggleOmniPalette)
                                            initial

                                    let reader =
                                        TranscriptState().SetEntries [ toolEntry "trace" "Read" "" "" "detail" ]

                                    ClientTransition.commitReaders
                                        (state.interaction.readers.Add(state.readerKey, reader))
                                        state
                                else
                                    initial

                            let state =
                                { initial with
                                    preferences =
                                        { initial.preferences with
                                            backdropDim = dim
                                        }
                                    interaction =
                                        { initial.interaction with
                                            avatar = Some { stage with uiHidden = hidden }
                                        }
                                }

                            let layout =
                                UiLayout.arrange
                                    UiViewState.Empty
                                    ""
                                    (ClientPresentationFixture.renderView inputs state)
                                    bounds
                                    bounds

                            let buffer = CellBuffer(bounds.Width, bounds.Height)
                            let path = System.Collections.Generic.HashSet<Arranged>(HashIdentity.Reference)
                            let theme = TerminalTheme.theme palette

                            UiDraw.draw theme UiViewState.Empty "" path ValueNone theme.Text buffer layout
                            |> ignore

                            buffer

                        for stage in [ AvatarInteraction.initial; AvatarInteraction.initial ] do
                            let visible = render stage 37 false false

                            Expect.exists
                                visible.GraphicsScrims
                                (fun scrim ->
                                    scrim.Column = 2
                                    && scrim.Row = 1
                                    && scrim.Columns = 12
                                    && scrim.Rows = 2
                                    && scrim.Amount = 0.37)
                                "diagnostic panel uses its own bounds"

                            Expect.equal visible[79, 1].Style.Background bright "the empty landing area stays bright"

                            let hidden = render stage 37 true false
                            let hint = List.exactlyOne hidden.GraphicsScrims

                            Expect.equal
                                (hint.Row, hint.Rows, hint.Amount)
                                (23, 1, 0.37)
                                "only the bottom hint is dimmed while watching"

                            Expect.equal hidden[79, 1].Style.Background bright "the stage stays bright"

                            for hidden in [ false; true ] do
                                let clear = render stage 0 hidden false
                                Expect.isEmpty clear.GraphicsScrims "0% skips every scrim"

                                Expect.equal
                                    clear[79, 23].Style.Background
                                    bright
                                    "no dimming behind the hint or composer"

                            let covered = render stage 60 false true
                            Expect.stringContains (covered.RowText 1) "Diagnostics" "diagnostics draw above the palette"

                            Expect.equal
                                covered[2, 1].Style.Foreground
                                palette.Foreground
                                "diagnostic ink stays unfrosted"

                    testCase "unhovered reasoning keeps active and failed status ink undimmed"
                    <| fun () ->
                        let palette =
                            { TerminalTheme.createForBackground None with
                                Placeholder = Default
                                Muted = Default
                            }

                        let bounds = { X = 0; Y = 0; Width = 80; Height = 5 }

                        for state, expected in [ ItemState.Running, palette.Accent; ItemState.Failed, palette.Error ] do
                            let entry =
                                { toolEntry "reasoning" "Thinking" "" "" "" with
                                    kind = Reasoning
                                    state = state
                                    summary =
                                        {
                                            parts = [ ActionPart, "Thinking"; StatusPart, state.key ]
                                        }
                                }

                            let reader = TranscriptState().SetEntries [ entry ]

                            let view =
                                ConversationView.elementFromSnapshot "reader" palette reader ignore ignore

                            let buffer = CellBuffer(bounds.Width, bounds.Height)

                            match view.Node with
                            | Canvas spec -> spec.Draw(Painter(buffer, bounds, bounds))
                            | _ -> failtest "Expected a conversation canvas"

                            let _, _, label = TranscriptSummaryLayout.summaryStatus entry |> Option.get
                            let text = buffer.RowText 0
                            let column = text.IndexOf(label, StringComparison.Ordinal)
                            Expect.isGreaterThanOrEqual column 0 label
                            Expect.equal buffer[column, 0].Style.Foreground expected "status keeps its semantic color"
                            Expect.equal buffer[column, 0].Style.Attributes TextAttributes.Bold "status clears Dim"

                    testCase "each detail has a separate non-selectable rail and blank separator"
                    <| fun () ->
                        let entries =
                            [
                                toolEntry "t1" "Read" "src/A.fs" "10 lines" "alpha"
                                { toolEntry "r" "Thinking" "" "" "trace one\ntrace two" with
                                    kind = Reasoning
                                }
                                toolEntry "t3" "Edit" "src/B.fs" "ok" "gamma"
                            ]
                            |> List.map (fun item -> { item with expanded = true })

                        let rows = TranscriptState().SetEntries(entries).Layout(80, 20).Rows
                        Expect.equal rows.Length 9 "headers and bodies with two blank separators"
                        Expect.all [ rows[2]; rows[6] ] _.IsEmpty "between any pair of details"

                        Expect.all
                            rows
                            (fun row ->
                                not (row.text.Contains "╭─" || row.text.Contains "├─" || row.text.Contains "╰─"))
                            "no connected tree"

                        let buffer = CellBuffer(80, 20)

                        let bounds =
                            {
                                X = 0
                                Y = 0
                                Width = buffer.Width
                                Height = buffer.Height
                            }

                        let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                        let view =
                            ConversationView.elementWithChrome
                                "conversation"
                                palette
                                (TranscriptState().SetEntries entries)
                                ignore
                                ignore
                                None
                                "⠋"
                                None
                                false

                        let draw target hover =
                            match view.Node with
                            | Canvas spec -> spec.Draw(Painter(target, bounds, bounds, ?hover = hover))
                            | _ -> failtest "Expected a canvas"

                        draw buffer None

                        for line in [ 1; 4; 5; 8 ] do
                            let rail = buffer[0, line]
                            Expect.equal rail.Text "┆" "each body gets its own rail"
                            Expect.isTrue rail.NoSelect "the rail is decorative"
                            Expect.isTrue buffer[1, line].NoSelect "rail padding is decorative"
                            Expect.equal rail.Style.Foreground palette.Hairline "unhovered rail uses hairline"

                        let hovered = CellBuffer(80, 20)
                        draw hovered (Some(struct (5, 5)))
                        Expect.equal hovered[0, 3].Style.Foreground palette.Accent "body hover brightens disclosure"
                        Expect.equal hovered[0, 4].Style.Foreground palette.Accent "other body rail lights too"
                        Expect.equal hovered[0, 5].Style.Foreground palette.Accent "hovered line rail lights"

                        for line in [ 3; 4; 5 ] do
                            let quiet = buffer[2, line].Style
                            let active = hovered[2, line].Style
                            Expect.equal quiet.Foreground palette.Placeholder "reasoning uses the subtle theme ink"

                            Expect.equal
                                (quiet.Attributes &&& TextAttributes.Dim)
                                TextAttributes.None
                                "explicit placeholder ink needs no dim attribute"

                            Expect.equal active.Foreground palette.Foreground "hover lifts reasoning text"

                            Expect.equal
                                (active.Attributes &&& TextAttributes.Dim)
                                TextAttributes.None
                                "hover removes dim"

                        Expect.equal hovered[0, 8].Style.Foreground palette.Hairline "adjacent block stays independent"

                        Expect.equal
                            hovered[2, 4].Style.Background
                            buffer[2, 4].Style.Background
                            "hover preserves backdrop"

                    testCase "conversation hover distinguishes detail blocks and the code Copy region"
                    <| fun () ->
                        let palette = TerminalTheme.createForBackground None

                        let bounds =
                            {
                                X = 0
                                Y = 0
                                Width = 64
                                Height = 12
                            }

                        let entries =
                            [
                                { toolEntry "one" "Read" "" "" "first" with
                                    expanded = true
                                }
                                { toolEntry "two" "Read" "" "" "```text\nsecond\n```" with
                                    expanded = true
                                }
                            ]

                        let reader =
                            TranscriptState().SetEntries(entries).Layout(bounds.Width, bounds.Height)

                        let view =
                            ConversationView.elementFromSnapshot "conversation" palette reader ignore ignore

                        let hit = view.HoverHit.Value bounds

                        let header =
                            reader.VisibleRows |> Array.findIndex (fun row -> row.style = CodeHeader)

                        let copy = bounds.Width - ReaderInteraction.copyCodeLabel.Length

                        Expect.equal (hit 3 0) (hit 4 1) "header and body share one block target"
                        Expect.notEqual (hit 3 0) (hit 3 header) "a different block changes the target"
                        Expect.notEqual (hit (copy - 1) header) (hit copy header) "entering Copy changes the target"
                        Expect.equal (hit copy header) (hit (copy + 1) header) "movement within Copy keeps its target"

                    testCase "folded Tool hover brightens its header and expanded hover preserves code and link styles"
                    <| fun () ->
                        let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))
                        let tool = toolEntry "tool" "Run" "" "ok" "plain `code` [site](https://example.com)"
                        let bounds = { X = 0; Y = 0; Width = 64; Height = 8 }

                        let draw expanded hover =
                            let reader = TranscriptState().SetEntries [ { tool with expanded = expanded } ]

                            let view =
                                ConversationView.elementFromSnapshot "conversation" palette reader ignore ignore

                            let buffer = CellBuffer(bounds.Width, bounds.Height)

                            match view.Node with
                            | Canvas spec -> spec.Draw(Painter(buffer, bounds, bounds, ?hover = hover))
                            | _ -> failtest "Expected a canvas"

                            buffer

                        let ordinary = draw false None
                        let hovered = draw false (Some(struct (3, 0)))
                        let expanded = draw true None
                        let expandedHover = draw true (Some(struct (3, 1)))

                        Expect.equal (ordinary.RowText(1).Trim()) "" "the folded body is absent"

                        Expect.notEqual
                            hovered[0, 0].Style.Foreground
                            ordinary[0, 0].Style.Foreground
                            "header brightens"

                        let foreground (word: string) (buffer: CellBuffer) =
                            let column = buffer.RowText(1).IndexOf(word, StringComparison.Ordinal)
                            Expect.isGreaterThanOrEqual column 0 ("body contains " + word)
                            buffer[column, 1].Style.Foreground

                        Expect.equal
                            (foreground "plain" expanded)
                            palette.Foreground
                            "expanded output stays at normal foreground"

                        for word, color in [ "code", palette.InlineCode; "site", palette.Link ] do
                            Expect.equal (foreground word expanded) color "expanded output keeps the explicit style"
                            Expect.equal (foreground word expandedHover) color "hover keeps the explicit style"

                    testCase "fuzzy command ranking and Ctrl+P omni-palette preserve composer draft"
                    <| fun () ->
                        let choice name =
                            {
                                name = name
                                description = name
                                disabledReason = None
                                action = name
                            }

                        let choices =
                            [ choice "Model"; choice "Sessions"; choice "Rewind"; choice "Status" ]

                        let ssMatches = CommandCompletion.ofQuery "ss" choices |> CommandCompletion.matches
                        Expect.isNonEmpty ssMatches "subsequence ss matches sessions"
                        Expect.equal ssMatches[0].name "Sessions" "ss ranks sessions first"

                        let rwMatches = CommandCompletion.ofQuery "rw" choices |> CommandCompletion.matches

                        Expect.equal
                            (rwMatches |> List.tryHead |> Option.map _.name)
                            (Some "Rewind")
                            "rw matches rewind"

                        let modMatches =
                            CommandCompletion.ofQuery "mod" choices |> CommandCompletion.matches

                        Expect.equal
                            (modMatches |> List.tryHead |> Option.map _.name)
                            (Some "Model")
                            "mod ranks prefix match"

                        let initial = ClientState.create (absolutePath "/project") "main"
                        let key = EditorKey.Message "main"

                        let drafted, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Act(ClientAction.SetEditor(key, TextEditor "unsent draft")))
                                initial

                        let opened, _ =
                            ClientTransition.update 0L (ClientEvent.Act ClientAction.OpenOmniPalette) drafted

                        Expect.isSome opened.interaction.omniPalette "Ctrl+P opens omniPalette"

                        Expect.equal opened.focusOrigin.region FocusRegion.Omni "omni-palette captures modal focus"

                        Expect.equal
                            (ClientEditors.editor key "" opened).Text
                            "unsent draft"
                            "opening omni-palette leaves composer draft untouched"

                        let closed, _ =
                            ClientTransition.update 0L (ClientEvent.Act ClientAction.CloseOmniPalette) opened

                        Expect.isNone closed.interaction.omniPalette "closing clears omniPalette"
                        Expect.equal closed.focusOrigin.region FocusRegion.Composer "closing restores composer focus"

                        Expect.equal
                            (ClientEditors.editor key "" closed).Text
                            "unsent draft"
                            "closing omni-palette retains composer draft"

                        let literalState, _ =
                            makeState (makeSession SessionRunState.Idle 0L None None None 200000L) []
                            |> ClientTransition.update
                                0L
                                (ClientEvent.Act(ClientAction.SetEditor(key, TextEditor "/etc/hosts\\")))

                        let afterSubmit, submitEffects =
                            ClientTransition.update 0L (ClientEvent.Act ClientAction.ComposerEnter) literalState

                        Expect.equal
                            (ClientEditors.editor key "" afterSubmit).Text
                            ""
                            "submitting literal path and backslash clears composer draft"

                        Expect.isTrue
                            (submitEffects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Message message) -> message.text = "/etc/hosts\\"
                                 | _ -> false))
                            "leading slash and trailing backslash submit literal message text"

                    testCase "full-width prose, dynamic envelope, compacted seam and rewind scrub"
                    <| fun () ->
                        let longProse = String.replicate 22 "word "
                        let longCode = "```text\n" + String.replicate 22 "code " + "\n```"

                        let assistantEntry =
                            {
                                id = "asst-lane"
                                kind = TranscriptKind.AssistantMessage
                                summary = TranscriptSummary.plain ""
                                text = longProse + "\n\n" + longCode
                                readFailed = false
                                state = ItemState.Complete
                                complete = true
                                expanded = false
                            }

                        let laneRows = TranscriptState().SetEntries([ assistantEntry ]).Layout(120, 20).Rows

                        let proseRows =
                            laneRows |> Array.filter (fun r -> r.style = Prose && r.text.Trim() <> "")

                        let codeRows = laneRows |> Array.filter (fun r -> r.style = Code)

                        Expect.hasLength proseRows 1 "prose longer than 74 cells fits in the wide viewport"
                        Expect.isGreaterThan proseRows[0].DisplayWidth 100 "the line uses the available measure"
                        Expect.exists codeRows (fun r -> r.DisplayWidth > 100) "code uses the same viewport"

                        let compacted =
                            {
                                id = "comp-1"
                                kind = TranscriptKind.Compacted
                                summary = TranscriptSummary.plain "Context compacted · through #12"
                                text = "Conversation summary through position 12.\nRetained architecture notes."
                                readFailed = false
                                state = ItemState.Complete
                                complete = true
                                expanded = false
                            }

                        let userAfter =
                            {
                                id = "u-after"
                                kind = TranscriptKind.UserMessage
                                summary = TranscriptSummary.plain ""
                                text = "Next prompt"
                                readFailed = false
                                state = ItemState.Complete
                                complete = true
                                expanded = false
                            }

                        let compState =
                            TranscriptState().SetEntries([ compacted; userAfter ]).Layout(80, 12)

                        let compText = compState.Rows |> Array.map (rowText 80)

                        Expect.stringContains
                            compText[0]
                            "✦ ▸ Context compacted · through #12"
                            "compacted summary renders decorative rule seam"

                        let copiedAcross =
                            compState
                                .BeginSelectionAt(TranscriptPosition.Summary { entryId = "comp-1"; offset = 0 })
                                .ExtendSelectionAt(TranscriptPosition.Text { entryId = "u-after"; offset = 11 })
                                .SelectedText

                        Expect.equal
                            copiedAcross
                            "Next prompt"
                            "unexpanded compacted seam stays excluded from copied transcript text"

                    testCase "hardware keycap buttons contrast on Surface drawers and Settings sub-deck stays unified"
                    <| fun () ->
                        let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                        let uiTheme = TerminalTheme.theme palette

                        let drawerButton =
                            Ui.paint
                                { Style.Default with
                                    Background = palette.Surface
                                }
                                (Ui.button "Tools" ignore |> Ui.key "btn")

                        let bounds = { X = 0; Y = 0; Width = 20; Height = 1 }

                        let arranged = UiLayout.arrange UiViewState.Empty "" drawerButton bounds bounds
                        let buffer = CellBuffer(20, 1)
                        let focusSet = System.Collections.Generic.HashSet<Arranged>(HashIdentity.Reference)

                        UiDraw.draw uiTheme UiViewState.Empty "" focusSet ValueNone uiTheme.Text buffer arranged
                        |> ignore

                        Expect.equal buffer[0, 0].Text "[" "unfocused drawer button renders left keycap bracket"
                        Expect.equal buffer[6, 0].Text "]" "unfocused drawer button renders right keycap bracket"

                        Expect.equal
                            buffer[1, 0].Style.Background
                            palette.Surface
                            "unfocused button inherits its canvas without a mismatched pill"

                        Expect.equal
                            buffer[1, 0].Style.Foreground
                            palette.Foreground
                            "unfocused label stays quiet in the text foreground"

                        let commandNames = CommandRegistry.registry |> List.map _.name
                        Expect.isFalse (List.contains "Preferences" commandNames) "pruned Preferences command"
                        Expect.isFalse (List.contains "Connection setup" commandNames) "pruned Connection setup command"
                ]
        ]
