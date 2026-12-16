namespace Galatea.Tui

open System
open System.Threading.Tasks
open Galatea
open Galatea.Avatar
open Galatea.Engine
open Galatea.Terminal

[<RequireQualifiedAccess; NoEquality; NoComparison>]
type internal Backdrop =
    | Off
    | Companion of CompanionView * CompanionPack
    | Model3D of AvatarView

    member this.Close() =
        match this with
        | Off -> Task.CompletedTask
        | Companion(view, _) -> (view :> IAsyncDisposable).DisposeAsync().AsTask()
        | Model3D view -> view.CloseAsync()

    member this.Configure caps =
        match this with
        | Off -> ()
        | Companion(view, _) -> view.ConfigureTerminal caps
        | Model3D view -> view.ConfigureTerminal caps

    member this.BeforeFrame() =
        match this with
        | Off -> None
        | Companion(view, _) -> view.BeforeFrame()
        | Model3D view -> view.BeforeFrame()

    member this.Drawn(cells: CellBuffer) =
        match this with
        | Model3D view -> view.PublishScrims(cells.Width, cells.Height, cells.GraphicsScrims)
        | Companion _
        | Off -> ()

[<RequireQualifiedAccess; NoEquality; NoComparison>]
type internal UiAction =
    | Edit of TextEditor
    | Submit
    | Shortcut of string
    | Interrupt
    | Complete
    | Choose of Completion option
    | Scroll of int
    | Decide of ApprovalDecision
    | DecideBatch of ApprovalDecision
    | Stage of StageAction

module internal TuiView =
    let private backdrop current (runner: AvatarDirectorRunner) caps palette width height (s: TuiState) act =
        let visible = width >= 68 && height >= 16
        let dispatch = UiAction.Stage >> act
        let publish () = runner.Publish(s.meta.id, s.director)

        match current with
        | Backdrop.Off -> None
        | Backdrop.Companion(view, pack) ->
            if visible then
                view.Publish(width, height, CompanionOptions.defaults, Some pack, palette, false, publish ())
                view.RenderBackdrop(width, height, s.avatar, dispatch, runner.Poke, palette)
            else
                view.Suspend()
                None
        | Backdrop.Model3D view ->
            let preferred = AvatarInteraction.automaticGraphics (Some caps)

            match AvatarInteraction.display preferred (Some view.Options) CompanionOptions.defaults with
            | StageDisplay.Companion _ -> None
            | StageDisplay.Model3D(mode, _) ->
                let show = visible && AvatarInteraction.model3DBackdropActive width height

                view.Publish(
                    width,
                    (if show then height else 0),
                    s.avatar,
                    mode,
                    view.Options.Color,
                    publish (),
                    palette,
                    true
                )

                if show then
                    Some(view.RenderBackdrop(width, height, s.avatar, dispatch, runner.Poke, palette))
                else
                    None

    let private ink (p: TerminalPalette) (row: TranscriptRow) (cell: TranscriptCell) =
        let has flag =
            cell.emphasis &&& flag <> InlineStyle.None

        let color =
            match cell.token with
            | TokenKind.Keyword -> p.Keyword
            | TokenKind.Literal -> p.Literal
            | TokenKind.Comment -> p.Comment
            | TokenKind.Number -> p.Number
            | TokenKind.TypeName -> p.TypeName
            | TokenKind.Function -> p.Function
            | TokenKind.Operator -> p.Operator
            | TokenKind.Punctuation
            | TokenKind.MdHeadingPunctuation -> p.Punctuation
            | TokenKind.Constant -> p.Constant
            | TokenKind.Property -> p.Property
            | TokenKind.Added -> p.Added
            | TokenKind.Removed -> p.Removed
            | TokenKind.Macro -> p.Macro
            | TokenKind.Variable -> p.Variable
            | TokenKind.Section
            | TokenKind.Meta -> p.Section
            | TokenKind.Regex -> p.Regex
            | TokenKind.Hunk -> p.Hunk
            | TokenKind.MdHeading -> p.Heading
            | TokenKind.MdCode -> p.InlineCode
            | TokenKind.MdLink -> p.Link
            | TokenKind.MdQuote -> p.Quote
            | TokenKind.MdList -> p.ListMarker
            | TokenKind.Plain when has InlineStyle.Code -> p.InlineCode
            | TokenKind.Plain when has InlineStyle.Link -> p.Link
            | TokenKind.Plain ->
                match cell.role with
                | CellRole.DetailRail -> p.Hairline
                | CellRole.UserBeam
                | CellRole.Source
                | CellRole.DetailSuccess
                | CellRole.TableSeparator
                | CellRole.ListMarker
                | CellRole.QuoteRail _
                | CellRole.Disclosure
                | CellRole.CompactionEmblem ->
                    match row.style with
                    | UserDivider -> p.Hairline
                    | Heading
                    | Subheading
                    | TableHeader -> p.Heading
                    | CodeHeader
                    | Omission
                    | Quote -> p.Muted
                    | ReadFailure
                    | AlertHeader AlertKind.Caution -> p.Error
                    | DetailHeader
                    | AlertHeader(AlertKind.Note | AlertKind.Tip | AlertKind.Important | AlertKind.Warning) -> p.Accent
                    | Prose
                    | Rule
                    | AlertBody _
                    | Code
                    | Math
                    | TableDivider
                    | Table ->
                        if cell.role = CellRole.UserBeam then
                            p.Accent
                        elif row.kind = TranscriptKind.Notice || row.kind = TranscriptKind.PendingQuestion then
                            p.Info
                        else
                            p.Foreground
            // TokenKind is a byte enum. Reject unnamed values.
            | unknown -> invalidArg (nameof cell) $"Unknown token kind {byte unknown}."

        let mutable style = Style.foreground color

        let add attr =
            style <- Style.withAttributes attr style

        if has InlineStyle.Strong || row.style = Heading then
            add TextAttributes.Bold

        if has InlineStyle.Emphasis then
            add TextAttributes.Italic

        if has InlineStyle.Strike then
            add TextAttributes.Strikethrough

        if has InlineStyle.Link then
            add TextAttributes.Underline

        style

    let private pane p (s: TuiState) (reading: TranscriptState) act =
        let draw (canvas: Painter) =
            let rows = reading.VisibleRows

            for y = 0 to rows.Length - 1 do
                let row = rows[y]
                let matched = s.matches.Contains row.entryId
                let mutable x = if row.horizontal then -reading.HorizontalOffset else 0

                for cell in row.cells do
                    if x < canvas.Width && x + cell.width > 0 then
                        let style = ink p row cell

                        let style =
                            if matched then
                                Style.withBackground p.FindMatchBackground style
                            else
                                style

                        canvas.Write(x, y, cell.text, style) |> ignore

                    x <- x + cell.width

            if rows.Length = 0 && canvas.Width > 24 && canvas.Height >= 3 then
                canvas.Write(1, 1, "Start a conversation   /help", Style.foreground p.Muted)
                |> ignore

        Ui.canvas
            {
                Draw = draw
                Measure = (fun _ -> 1)
                Focusable = false
            }
        |> Ui.fill
        |> Ui.key "transcript"
        |> Ui.bind (fun b -> b.Wheel <- Some(fun delta _ -> act (UiAction.Scroll delta)))

    let private composer (p: TerminalPalette) (s: TuiState) (shortcuts: ApprovalFrame option) height act =
        let edit = UiAction.Edit >> act
        let editor = s.editor

        let configure (b: Bindings) =
            let bind key action =
                TerminalKeys.bind b key (fun () -> act action)

            TerminalKeys.configureLineEditing editor edit b
            TerminalKeys.bindAction b KeyActionId.ComposerNewline (fun () -> edit (editor.Insert "\n"))
            bind "Enter" UiAction.Submit
            bind "Ctrl+C" UiAction.Interrupt
            bind "Ctrl+E" (UiAction.Shortcut "/editor")
            bind "Ctrl+V" (UiAction.Shortcut "/paste")
            bind "Ctrl+S" (UiAction.Shortcut "!share")
            bind "Tab" UiAction.Complete
            bind "PageUp" (UiAction.Scroll -height)
            bind "PageDown" (UiAction.Scroll height)
            bind "Ctrl+Up" (UiAction.Scroll -3)
            bind "Ctrl+Down" (UiAction.Scroll 3)

            match s.completion with
            | Some popup ->
                let move n =
                    UiAction.Choose(
                        Some
                            { popup with
                                index = (popup.index + n + popup.choices.Length) % popup.choices.Length
                            }
                    )

                bind "Up" (move -1)
                bind "Down" (move 1)
                bind "Esc" (UiAction.Choose None)
                bind "Enter" UiAction.Complete
            | None -> ()

            match shortcuts with
            | None -> ()
            | Some shown ->
                let decide text action =
                    b.Bind(KeyPress.Of(Key.Character text), (fun () -> act action), BindingRole.StandaloneText)

                decide "Y" (UiAction.Decide Approve)
                decide "N" (UiAction.Decide(Deny None))

                if not shown.denyIds.IsEmpty then
                    decide "A" (UiAction.DecideBatch Approve)
                    decide "D" (UiAction.DecideBatch(Deny None))

        Ui.editor
            {
                Editor = editor
                OnChange = edit
                Prompt = "› "
                PromptStyle = Style.foreground p.Accent
                Placeholder =
                    if s.history.status = SessionStatus.Idle then
                        "Message Galatea"
                    else
                        "Steer this turn"
                ShowPlaceholderWhenFocused = true
                Wrap = true
                Multiline = true
                MinimumRows = 1
                MaximumRows = min 6 (max 1 (height / 3))
            }
        |> Ui.key "composer"
        |> Ui.bind configure
        |> TerminalTheme.inputWell p

    let private line color text =
        Ui.spans Ellipsis [ [ Ui.span (Cli.display text) (Style.foreground color) ] ]
        |> Ui.fixedHeight 1

    let private header (p: TerminalPalette) width (s: TuiState) =
        let m, h = s.meta, s.history

        let title =
            if m.title = "" then
                "Galatea"
            else
                TranscriptPresentation.excerpt 22 m.title

        let id = m.id.Substring(0, min 8 m.id.Length)
        let mode = if m.readOnly then "PLAN" else string m.autonomy

        let status =
            if not s.director.Connected then "Offline"
            elif not h.pendingApprovals.IsEmpty then "Approval"
            elif not h.pendingQuestions.IsEmpty then "Question"
            else string h.status

        let model = if m.model = "" then "/setup" else m.model

        let color =
            if h.pendingApprovals.IsEmpty && h.pendingQuestions.IsEmpty then
                p.Accent
            else
                p.Attention

        let count n noun =
            let suffix = if n = 1 then "" else "s"
            Ui.span $" {n} {noun}{suffix} " (Style.foreground p.Muted)

        Ui.spans
            Ellipsis
            [
                [
                    Ui.span $" {status} " (Style.foreground color |> Style.withAttributes TextAttributes.Bold)
                    match s.focusedAgent with
                    | Some agentId ->
                        let agent = TuiState.agentLabel h.activeChildren agentId

                        Ui.span
                            (Cli.display $" @{TranscriptPresentation.excerpt 22 agent} ")
                            (Style.foreground p.Accent)
                    | None -> ()
                    if not h.activeChildren.IsEmpty then
                        count h.activeChildren.Length "agent"
                    if not s.childTools.IsEmpty then
                        count s.childTools.Count "tool"
                    if not s.childStreaming.IsEmpty then
                        Ui.span $" {s.childStreaming.Count} streaming " (Style.foreground p.Muted)
                    Ui.span (Cli.display $" {title} · {id}  {model}  {mode}") (Style.foreground p.Foreground)
                    if width > 50 && not h.activeProcs.IsEmpty then
                        count h.activeProcs.Length "proc"
                ]
            ]
        |> Ui.fixedHeight 1

    let private approvalTray width (s: TuiState) =
        match TuiState.currentApproval s with
        | None -> None, None
        | Some(_, a, deciding) ->
            let count = s.history.pendingApprovals.Count
            let depth = if count > 1 then $"(1/{count}) " else ""
            let agent = $" {depth}{TuiState.approvalAgent s.history.activeChildren a}"
            let label = $"{agent} · {a.toolName}"
            let hints = "[y] Approve  [n] Deny"

            let hasReason = not (String.IsNullOrWhiteSpace(Cli.display a.reason))

            if deciding then
                Some(a, [ $"{label}   Deciding…" ]), None
            elif s.editor.Length <> 0 then
                let shown =
                    { TuiState.approvalFrame s a with
                        approveIds = []
                        denyIds = []
                    }

                Some(a, [ $"{label}   Clear draft for shortcuts" ]), Some(shown, 1, 1, hasReason)
            else
                let frame = TuiState.approvalFrame s a

                let batch =
                    $"{agent}   {hints}  [a] Approve {frame.approveIds.Length} {a.toolName}  [d] Deny {frame.denyIds.Length}"

                let single = $"{label}   {hints}"
                let multiple = frame.denyIds.Length > 1
                let measure text = TextWidth.measure (Cli.display text)

                let full = if multiple then batch else single
                let keys = if multiple then [ "y"; "n"; "a"; "d" ] else [ "y"; "n" ]

                let heading =
                    if measure full <= width then
                        [ full ]
                    elif width < 3 * keys.Length then
                        if width < 3 then
                            keys
                        else
                            keys
                            |> List.map (fun key -> $"[{key}]")
                            |> List.chunkBySize (width / 3)
                            |> List.map (String.concat "")
                    else
                        let counted = $"[y] [n] [a]×{frame.approveIds.Length} [d]×{frame.denyIds.Length}"

                        let compact =
                            if multiple && measure counted <= width then
                                counted
                            elif not multiple && hints.Length <= width then
                                hints
                            else
                                let separator = if 4 * keys.Length - 1 <= width then " " else ""
                                keys |> List.map (fun key -> $"[{key}]") |> String.concat separator

                        let room = width - measure compact - 1

                        if room <= 0 then
                            [ compact ]
                        else
                            let spans = UiDraw.ellipsize [ Ui.span (Cli.display label) Style.Default ] room
                            let prefix = spans |> List.map _.Text |> String.concat ""
                            [ prefix + " " + compact ]

                let shown =
                    if multiple then
                        frame
                    else
                        { frame with
                            approveIds = []
                            denyIds = []
                        }

                let headingWidth = heading |> List.map measure |> List.max
                Some(a, heading), Some(shown, headingWidth, heading.Length, hasReason)

    let private tray (p: TerminalPalette) height (s: TuiState) approval =
        Ui.vertical
            [
                match approval with
                | None -> ()
                | Some((a: ApprovalRequest), (heading: string list)) ->
                    yield
                        Ui.spans
                            Ellipsis
                            [
                                for text in heading -> [ Ui.span (Cli.display text) (Style.foreground p.Attention) ]
                            ]
                        |> Ui.fixedHeight heading.Length
                        |> Ui.key "approval"

                    for key, value in [ "approval-action", a.action; "approval-reason", a.reason ] do
                        yield
                            Ui.wrapped ((Cli.display value).TrimStart())
                            |> Ui.fixedHeight (if height >= 23 then 2 else 1)
                            |> Ui.key key
                match s.completion with
                | Some popup ->
                    let count = min 4 (max 1 (height / 6))
                    let start = max 0 (popup.index - count + 1)

                    for i in start .. min (popup.choices.Length - 1) (start + count - 1) do
                        if i = popup.index then
                            yield line p.Accent (" › " + popup.choices[i])
                        else
                            yield line p.Muted ("   " + popup.choices[i])
                | None -> ()
                if
                    s.prefs.shareShellOutput
                    || not s.images.IsEmpty
                    || s.editor.Text.StartsWith("!", StringComparison.Ordinal)
                then
                    let share =
                        if s.prefs.shareShellOutput then
                            "Share output ON"
                        else
                            "Local only"

                    let images =
                        s.images
                        |> List.map (fun m -> $"[{m.mimeType} {m.bytes} B]")
                        |> String.concat " "

                    yield line p.Attention $" {share}  {images}"
            ]

    let visibleApproval root (shown: ApprovalFrame, headingWidth, headingHeight, hasReason) =
        let visible key width height =
            UiLayout.tryFind (fun node -> node.Element.Key = key) root
            |> Option.exists (fun node -> node.Clip.Height >= height && node.Clip.Width >= width)

        let visibleText key =
            UiLayout.tryFind (fun node -> node.Element.Key = key) root
            |> Option.exists (fun node ->
                node.Clip.Width > 0
                && node.Clip.Height > 0
                && (node.WrappedRows
                    |> List.truncate node.Clip.Height
                    |> List.exists (fun (line, _) ->
                        line |> List.exists (fun span -> not (String.IsNullOrWhiteSpace span.Text)))))

        if
            visible "approval" headingWidth headingHeight
            && visibleText "approval-action"
            && (not hasReason || visibleText "approval-reason")
        then
            Some shown
        else
            None

    let frame stage runner caps palette (struct (width, height)) (s: TuiState) shortcuts act =
        let layer = backdrop stage runner caps palette width height s act

        let p =
            if layer.IsSome then
                TerminalTheme.overBackdrop palette
            else
                palette

        let approval, shown = approvalTray width s

        let dock =
            Ui.vertical
                [
                    tray p height s approval
                    composer p s shortcuts (max 1 (height - 5)) act
                    if height >= 10 then
                        line p.Muted " Enter send   Alt+Enter newline   Tab complete   Ctrl+E edit   /help"
                ]

        let lines = max 1 (height - 1 - UiLayout.heightFor dock width)
        let reading = s.transcript.Layout(width, lines)

        let content =
            Ui.vertical [ header p width s; pane p s reading act; dock ] |> Ui.fill

        let root =
            match layer with
            | Some bg -> Ui.layers [ Ui.backdrop bg; Ui.layer (Ui.frostedScrim p.Scrim 0.42 content) ]
            | None -> TerminalTheme.canvas false p content

        (reading, shown),
        { UiFrame.Plain root with
            Theme = TerminalTheme.theme p
            SelectionStyle = TerminalTheme.selectionStyle p
        }
