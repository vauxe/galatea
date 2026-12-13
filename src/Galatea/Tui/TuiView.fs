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
    | Pmx of AvatarView

    member this.Close() =
        match this with
        | Off -> Task.CompletedTask
        | Companion(view, _) -> (view :> IAsyncDisposable).DisposeAsync().AsTask()
        | Pmx view -> view.CloseAsync()

    member this.Configure caps =
        match this with
        | Off -> ()
        | Companion(view, _) -> view.ConfigureTerminal caps
        | Pmx view -> view.ConfigureTerminal caps

    member this.BeforeFrame() =
        match this with
        | Off -> None
        | Companion(view, _) -> view.BeforeFrame()
        | Pmx view -> view.BeforeFrame()

    member this.Drawn(cells: CellBuffer) =
        match this with
        | Pmx view -> view.PublishScrims(cells.Width, cells.Height, cells.GraphicsScrims)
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
    | Decide of string * ApprovalDecision
    | DecideBatch of toolName: string option * ApprovalDecision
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
        | Backdrop.Pmx view ->
            let preferred = AvatarInteraction.automaticGraphics (Some caps)

            match AvatarInteraction.display preferred (Some view.Options) CompanionOptions.defaults with
            | StageDisplay.Companion _ -> None
            | StageDisplay.Pmx(mode, _) ->
                let show = visible && AvatarInteraction.pmxBackdropActive width height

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
                        if cell.role = CellRole.UserBeam then p.Accent
                        elif row.kind = TranscriptKind.Notice then p.Info
                        else p.Foreground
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

    let private composer (p: TerminalPalette) (s: TuiState) approval canBatch height act =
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

            match approval with
            | None -> ()
            | Some(key, (request: ApprovalRequest), deciding) ->
                let decide text action =
                    b.Bind(
                        KeyPress.Of(Key.Character text),
                        (fun () ->
                            if not deciding then
                                act action),
                        BindingRole.StandaloneText
                    )

                decide "Y" (UiAction.Decide(key, Approve))
                decide "N" (UiAction.Decide(key, Deny None))

                if canBatch then
                    decide "A" (UiAction.DecideBatch(Some request.toolName, Approve))
                    decide "D" (UiAction.DecideBatch(None, Deny None))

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
            else string h.status

        let model = if m.model = "" then "/setup" else m.model
        let color = if h.pendingApprovals.IsEmpty then p.Accent else p.Attention

        let count n noun =
            let suffix = if n = 1 then "" else "s"
            Ui.span $" {n} {noun}{suffix} " (Style.foreground p.Muted)

        Ui.spans
            Ellipsis
            [
                [
                    Ui.span $" {status} " (Style.foreground color |> Style.withAttributes TextAttributes.Bold)
                    match s.focusedAgent with
                    | Some agent ->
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

    let private tray (p: TerminalPalette) height (s: TuiState) approval canBatch =
        Ui.vertical
            [
                match approval with
                | None -> ()
                | Some(_, (a: ApprovalRequest), deciding) ->
                    let count = s.history.pendingApprovals.Count
                    let depth = if count > 1 then $"(1/{count}) " else ""

                    let heading =
                        if deciding then
                            $"{a.agentName} · {a.toolName}   Deciding…"
                        elif canBatch then
                            $"{a.agentName}   [y] Approve  [n] Deny  [a] Approve {a.toolName}  [d] Deny all"
                        else
                            $"{a.agentName} · {a.toolName}   [y] Approve  [n] Deny"

                    yield line p.Attention $" {depth}{heading}"

                    for value in [ a.action; a.reason ] do
                        yield
                            Ui.wrapped (" " + Cli.display value)
                            |> Ui.fixedHeight (if height >= 23 then 2 else 1)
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

    let frame stage runner caps palette (struct (width, height)) (s: TuiState) act =
        let layer = backdrop stage runner caps palette width height s act

        let p =
            if layer.IsSome then
                TerminalTheme.overBackdrop palette
            else
                palette

        let approval = TuiState.currentApproval s
        let canBatch = s.editor.Length = 0 && TuiState.undecidedApprovalCount s > 1

        let dock =
            Ui.vertical
                [
                    tray p height s approval canBatch
                    composer p s approval canBatch (max 1 (height - 5)) act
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

        reading,
        { UiFrame.Plain root with
            Theme = TerminalTheme.theme p
            SelectionStyle = TerminalTheme.selectionStyle p
        }
