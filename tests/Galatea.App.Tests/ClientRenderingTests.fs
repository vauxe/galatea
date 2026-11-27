module Galatea.App.ClientRenderingTests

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

let private makeSession state tokensCharged budgetLimit _balance estimatedTokens windowTokens : SessionSnapshot =
    { session = "sess-01"
      selector = "sess-01"
      title = Some "Alpha task"
      preview = ""
      parent = None
      state = state
      stepping = state = SessionRunState.Running
      binding =
        { provider = None
          model = "claude-sonnet"
          reasoning_effort = Some "high"
          workdir = absolutePath "/project"
          tools = []
          permission_mode = SessionPermissionMode.Ask }
      question = None
      root = "sess-01"
      profile = None
      workspace_write = None
      head = None
      budget_limit = budgetLimit
      instance = "inst-1"
      tokens_charged = tokensCharged
      context =
        { estimated_tokens = estimatedTokens
          window_tokens = windowTokens } }

let private makeState (session: SessionSnapshot) (items: ClientItem list) =
    let workdir = absolutePath "/project"
    let baseState = ClientState.create workdir "main"
    let conversation = baseState.conversations["main"]

    let itemMap = items |> List.map (fun item -> item.id, item) |> Map.ofList

    { baseState with
        connected = true
        nowMs = 4000L
        turnTimings =
            Map.ofList
                [ session.session,
                  { startedMs = 0L
                    firstByteReceived = true } ]
        sessionInstance = Some session.instance
        sessions = Map.ofList [ session.session, session ]
        conversations =
            baseState.conversations.Add(
                "main",
                { conversation with
                    session = Some session.session
                    modelChoice = BindingChoice.Inherited(Some session.binding.model)
                    items = itemMap }
            ) }

let private toolEntry id action subject outcome body =
    { id = id
      kind = TranscriptKind.Tool
      summary = { parts = [ ActionPart, action; SubjectPart, subject; OutcomePart, outcome ] }
      text = body
      state = ItemState.Complete
      complete = true
      expanded = false }

let private stubRenderer () =
    { new IAvatarRenderer with
        member _.Description = "Stub GPU"
        member _.ModelHeight = 10.f

        member _.Render(request, _) =
            System.Threading.Tasks.Task.FromResult(new CellFrame(request.Columns, request.Rows))

        member _.Pan(_, _, _, _, state) = state
        member _.Dispose() = () }

let private stubFocusControl () =
    { new IFocusControl with
        member _.FocusNext() = ()
        member _.FocusPrevious() = ()
        member _.FocusVertical _ = ()
        member _.FocusHorizontal _ = ()
        member _.Focus _ = () }

let private renderStageBuffer (avatar: AvatarView) width height (palette: TerminalPalette) =
    let element =
        avatar.RenderBackdrop(width, height, AvatarInteraction.create avatar.Options, ignore, palette)

    let buffer = CellBuffer(width, height)

    let bounds =
        { X = 0
          Y = 0
          Width = width
          Height = height }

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
        [ testList
              "unit"
              [ testCase "expanded tool previews render highlighted unified diff lines"
                <| fun () ->
                    let session = makeSession SessionRunState.Idle 0L None None None 100_000L
                    let call = HistoryResponseFixtures.call "call" "custom" "{}"

                    let assistant =
                        HistoryResponseFixtures.assistant session.session "write-turn" None 1L "" [ call ]

                    let outcome =
                        { HistoryResponseFixtures.outcome OutcomeKind.Returned "Updated" with
                            diff =
                                Some
                                    { text = "--- a/a\n+++ b/a\n@@ -1,1 +1,1 @@\n-old\n+new\n"
                                      complete = true } }

                    let finished =
                        HistoryResponseFixtures.finished session.session "result" (Some "write-turn") 2L "call" outcome

                    let apply notification state =
                        ClientTransition.update (ClientEvent.Received notification) state |> fst

                    let next =
                        ClientState.create session.binding.workdir session.selector
                        |> apply (Notification.Session session)
                        |> apply (Notification.Message assistant)
                        |> apply (Notification.Message finished)

                    let item = $"call:%s{assistant.id}/%s{call.id}"

                    let expanded, _ =
                        ClientTransition.update (ClientEvent.Act(ClientAction.ToggleDetails item)) next

                    let rows = (expanded.interaction.reader expanded.readerKey).Layout(100, 24).Rows

                    for line, token in [ "-old", TokenKind.Removed; "+new", TokenKind.Added; "@@ -1", TokenKind.Hunk ] do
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
                            stepping = false }

                    let notify session state =
                        ClientTransition.update (ClientEvent.Received(Notification.Session session)) state

                    let attention effects =
                        effects
                        |> List.choose (function
                            | ClientEffect.NotifyAttention message -> Some message
                            | _ -> None)

                    let blank = ClientState.create running.binding.workdir running.selector

                    let unfocused, _ =
                        ClientTransition.update (ClientEvent.TerminalFocusChanged false) blank

                    let baseline, initial = notify running unfocused
                    Expect.isEmpty (attention initial) "first snapshot establishes a baseline"

                    let elapsed =
                        ClientTransition.update (ClientEvent.ClockAdvanced 5000L) baseline |> fst

                    let _, finish = notify idle elapsed

                    Expect.equal
                        (attention finish)
                        [ "Galatea: finished (Alpha task)" ]
                        "blurred active Session finishes"

                    let waiting =
                        { running with
                            question =
                                Some
                                    { id = "one"
                                      kind = QuestionKind.Approval
                                      text = "Approve?"
                                      options = [] } }

                    let waitingState, asked = notify waiting baseline
                    Expect.equal (attention asked) [ "Galatea: waiting for input (Alpha task)" ] "new approval"
                    Expect.isEmpty (attention (notify waiting waitingState |> snd)) "a duplicate snapshot is silent"
                    Expect.isEmpty (attention (notify waiting unfocused |> snd)) "hydrating an open question is silent"

                    let focused, _ = notify running blank
                    Expect.isEmpty (attention (notify idle focused |> snd)) "viewing the active Session is silent"

                    let background, _ =
                        ClientTransition.update (ClientEvent.Act(ClientAction.NewSession "other")) focused

                    Expect.equal background.active (ActiveSurface.Session "other") "another Session is selected"

                    Expect.isEmpty
                        (attention (notify waiting background |> snd))
                        "a focused terminal stays silent across surfaces"

                    let off =
                        { background with
                            preferences =
                                { background.preferences with
                                    notifications = NotificationMode.Off } }

                    Expect.isEmpty (attention (notify waiting off |> snd)) "Off suppresses attention"

                    let reconnected, _ = ClientTransition.update ClientEvent.Reconnected baseline
                    Expect.isEmpty (attention (notify idle reconnected |> snd)) "reconnect hydration is silent"

                testCase "zero-width transcript glyphs display as one column and retain their source"
                <| fun () ->
                    for glyph in [ "\u200b"; "\ufeff"; "\u200d"; "\u0301" ] do
                        let entry =
                            { id = "zero-width"
                              kind = TranscriptKind.AssistantMessage
                              summary = TranscriptSummary.plain glyph
                              text = glyph
                              state = ItemState.Complete
                              complete = true
                              expanded = true }

                        let cell =
                            (TranscriptMarkdown.prepareEntry None entry).tail[0].cells |> Array.exactlyOne

                        let literal = TranscriptMarkdown.clusters glyph 0 |> Array.exactlyOne
                        let summary = TranscriptSummaryLayout.summaryGlyphs 80 "" entry |> Array.exactlyOne

                        for cell in [ cell; literal; summary ] do
                            Expect.equal (cell.text, cell.width, cell.copyText) (" ", 1, glyph) glyph

                testCase "streaming Markdown reuses completed lines and matches a fresh parse after appends and edits"
                <| fun () ->
                    let opening =
                        "First **paragraph**.\n\n[site](https://example.com)\n\n> Quote\n\n- item\n\n"

                    let fence = "```fsharp\nlet a = 1\n"
                    let table = "| name | value |\n| --- | --- |\n| a | b |\n"

                    let revisions =
                        [ opening + fence
                          opening + fence + "```\n\n" + table
                          opening + fence + "```\n\n" + table + "\nSecond paragraph\n\nThird line\n"
                          opening
                          + fence
                          + "```\n\n"
                          + table
                          + "\nSecond paragraph\n\nThird line\ncontinued"
                          opening + "Changed heading\n===\n\n" + table
                          opening + "A [label].\n\nAnother paragraph\n\n"
                          opening + "A [label].\n\nAnother paragraph\n\n[label]: https://example.com\n" ]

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
                                { id = "stream"
                                  kind = kind
                                  summary = TranscriptSummary.plain ""
                                  text = text
                                  state = ItemState.Streaming
                                  complete = false
                                  expanded = true }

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
                        { id = id
                          kind = kind
                          summary = TranscriptSummary.plain ""
                          text = text
                          state = ItemState.Complete
                          complete = true
                          expanded = true }

                    let alerts =
                        [ AlertKind.Note, "NOTE", palette.Accent
                          AlertKind.Tip, "TIP", palette.Added
                          AlertKind.Important, "IMPORTANT", palette.SecondaryAccent
                          AlertKind.Warning, "WARNING", palette.Attention
                          AlertKind.Caution, "CAUTION", palette.Error ]

                    let assistant =
                        item "assistant" AssistantMessage "---\n\n- [ ] open\n- [x] done\n\nInline $x_2$\n\n$$ y_3 $$"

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
                        { X = 0
                          Y = 0
                          Width = 80
                          Height = 40 }

                    let reader =
                        TranscriptState()
                            .SetEntries(entries)
                            .Layout(bounds.Width, bounds.Height)
                            .SetCursor(
                                TranscriptPosition.Text
                                    { entryId = math.id
                                      offset = emptyOffset }
                            )

                    let renderBuffer palette rewind =
                        let element =
                            ConversationView.elementWithChrome
                                "markdown"
                                palette
                                reader
                                (fun () -> reader)
                                ignore
                                ignore
                                ignore
                                ignore
                                ignore
                                ignore
                                ignore
                                ignore
                                None
                                None
                                rewind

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
                                    |> Seq.tryPick (fun (x, cell) -> if matches cell then Some buffer[x, y] else None)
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
                        Expect.isTrue (header.Style.Attributes.HasFlag TextAttributes.Bold) marker
                        Expect.equal (headerRail.Style.Foreground, bodyRail.Style.Foreground) (color, color) marker
                        Expect.equal body.Style.Foreground palette.Foreground marker

                    let foreground id style matches =
                        (displayed id style matches).Style.Foreground

                    Expect.equal (foreground "assistant" Rule (glyph "─")) palette.Hairline "rule"
                    Expect.equal (foreground "assistant" Prose (glyph "☐")) palette.Muted "unchecked"
                    Expect.equal (foreground "assistant" Prose (glyph "☑")) palette.Added "checked"
                    Expect.equal (foreground "assistant" Prose (glyph "₂")) palette.TypeName "inline math"
                    Expect.equal (foreground "assistant" TranscriptStyle.Math (glyph "₃")) palette.TypeName "block math"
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
                        [ "reasoning", AlertHeader AlertKind.Warning, "│ ⋮ ", palette.Muted
                          "reasoning", AlertBody AlertKind.Warning, "│ ⋮ ", palette.Muted
                          "tool", AlertHeader AlertKind.Tip, "  └ ", palette.Added
                          "tool", AlertBody AlertKind.Tip, "    ", palette.Added ] do
                        let y =
                            reader.VisibleRows
                            |> Array.findIndex (fun row -> row.entryId = id && row.style = style)

                        let prefix =
                            [| for x = 0 to 5 do
                                   buffer[x, y] |]

                        Expect.equal (prefix |> Array.map _.Text |> String.concat "") (spine + "▎ ") id

                        Expect.equal
                            (prefix |> Array.map (fun cell -> cell.Style.Foreground))
                            (Array.append (Array.replicate 4 palette.Hairline) (Array.replicate 2 railColor))
                            id

                    let emptyY =
                        reader.VisibleRows
                        |> Array.findIndex (fun row ->
                            row.entryId = math.id
                            && row.style = TranscriptStyle.Math
                            && row.sourceStart = emptyOffset)

                    let cursors =
                        [ for x = 0 to bounds.Width - 1 do
                              if buffer[x, emptyY].Style.Attributes.HasFlag TextAttributes.Reverse then
                                  yield x ]

                    Expect.equal cursors [ reader.VisibleRows[emptyY].DisplayWidth ] "an empty formula has one cursor"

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
                        (ghostedRail.Style.Attributes.HasFlag TextAttributes.Dim)
                        "ghosted rail remains dimmed"

                    let fallback =
                        render
                            { palette with
                                TypeName = Color.Default }
                            None

                    Expect.equal
                        (fallback "assistant" Prose (glyph "₂")).Style.Foreground
                        palette.Foreground
                        "inline fallback"

                    Expect.equal
                        (fallback "assistant" TranscriptStyle.Math (glyph "₃")).Style.Foreground
                        palette.Foreground
                        "block fallback" ]
          testList
              "integration"
              [ testCaseTask "arranged conversation draws the committed Markdown layout with an activity tip"
                <| fun () ->
                    task {
                        let palette = TerminalTheme.createForBackground None
                        let key = ReaderKey.Conversation "main"
                        let initial = ClientState.create "/project" "main"

                        let source text =
                            TranscriptState().SetEntries
                                [ { id = "reply"
                                    kind = TranscriptKind.AssistantMessage
                                    summary = TranscriptSummary.plain ""
                                    text = text
                                    state = ItemState.Complete
                                    complete = true
                                    expanded = true } ]

                        let stale = source "Unprepared source"
                        let dirty = source "**Prepared source**"
                        let mutable current = initial
                        let mutable arranged = Rect.Empty
                        let presentation = TestPresentation(80, 10)
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                        let view () =
                            ConversationView.elementWithChrome
                                "conversation"
                                palette
                                stale
                                (fun () -> current.interaction.reader key)
                                ignore
                                ignore
                                ignore
                                ignore
                                ignore
                                ignore
                                ignore
                                ignore
                                None
                                (Some [ Ui.span "Activity tip" Style.Default ])
                                None
                            |> Ui.fill

                        let app = UiApp(presentation.Device, view)

                        app.LayoutPrepared <-
                            fun bounds ->
                                arranged <- (bounds "conversation").Value

                                let readers = Map.ofList [ key, dirty ]

                                current <-
                                    current
                                    |> ClientTransition.commitReaders readers
                                    |> ClientPresentation.prepareReaderLayouts
                                        (ConversationView.transcriptHeight true)
                                        (Set.singleton key)
                                        bounds

                        presentation.Attach app
                        let running = app.RunAsync timeout.Token

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! presentation.WaitFor("Prepared source", timeout.Token)
                                        do! presentation.WaitFor("Activity tip", timeout.Token)
                                        let reader = current.interaction.reader key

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
                    } ]
          testList
              "unit"
              [ testCase "native-background surface hierarchy contrast SelectionTint and CellBuffer Dim"
                <| fun () ->
                    let cases =
                        [ "Auto dark", Some(18uy, 20uy, 26uy)
                          "Auto nord-dark", Some(46uy, 52uy, 64uy)
                          "Auto light", Some(248uy, 249uy, 250uy) ]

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
                            palette.Surface
                            palette.FloatingSurface
                            (sprintf "%s has distinct FloatingSurface" label)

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
                            (selectedKeyword.Attributes.HasFlag TextAttributes.Reverse)
                            (sprintf "%s selection uses translucent wash instead of reverse-video" label)

                    let buffer = CellBuffer(4, 1)

                    let rgbStyle =
                        { Style.Default with
                            Foreground = Rgb(220uy, 230uy, 240uy)
                            Background = Rgb(30uy, 35uy, 45uy) }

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
                        (buffer[1, 0].Style.Attributes.HasFlag TextAttributes.Dim)
                        "CellBuffer.Dim marks Default/Indexed cells with TextAttributes.Dim"

                testCase "horizon gauge, context badges, and token budgets"
                <| fun () ->
                    let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                    let idleZero =
                        makeState (makeSession SessionRunState.Idle 0L None (Some 500000L) (Some 850L) 1000L) []

                    let horizon = ClientChrome.horizonSpans palette 96 0 false idleZero |> spanText

                    Expect.stringContains
                        (ClientChrome.identity 80 idleZero)
                        "Alpha task"
                        "Session identity remains available outside telemetry"

                    Expect.stringContains
                        (ClientBottomPane.supporting 80 idleZero).context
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
                            parent = Some "sess-01" }

                    let withSubagent =
                        { idleZero with
                            sessions = idleZero.sessions.Add("child-01", childSession) }

                    Expect.stringContains
                        (ClientChrome.horizonSpans palette 120 0 false withSubagent |> spanText)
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
                            (makeSession SessionRunState.Running 1240L (Some 50000L) (Some 500000L) (Some 850L) 1000L)
                            []

                    let meteredHorizon =
                        ClientChrome.horizonSpans palette 96 1 false metered |> spanText

                    Expect.stringContains meteredHorizon "  1.2k/   50k tok" "horizon formats token usage and budget"

                    Expect.isFalse
                        (meteredHorizon.Contains("$", StringComparison.Ordinal))
                        "metered horizon omits currency"

                    let activeHorizon = ClientChrome.horizonSpans palette 96 1 true metered |> spanText

                    Expect.stringContains
                        activeHorizon
                        "thinking"
                        "horizon shows live pulse when main activity is hidden"

                    // The host's head is a message this client has not read and no read is pending.
                    let historyGap =
                        makeState
                            { makeSession SessionRunState.Idle 0L None None (Some 100L) 1000L with
                                head = Some "unread" }
                            []

                    let gapHorizon = ClientChrome.horizonSpans palette 96 0 false historyGap |> spanText
                    Expect.stringContains gapHorizon "History gap" "horizon shows history sync gap badge"

                    let noEffortSession = makeSession SessionRunState.Idle 0L None None None 1000L

                    let idleSilent =
                        makeState
                            { noEffortSession with
                                binding =
                                    { noEffortSession.binding with
                                        reasoning_effort = None } }
                            []

                    Expect.isFalse
                        ((ClientChrome.horizonSpans palette 96 0 false idleSilent |> spanText).Contains("effort"))
                        "horizon stays free of effort label when reasoning effort is unset"

                    Expect.stringContains
                        (ClientBottomPane.supporting 80 idleZero).hints
                        "? keys"
                        "datum advertises the inline shortcut tray"

                testCase "connected tabular audit spine renders without copy pollution"
                <| fun () ->
                    let entries =
                        [ toolEntry "t1" "Read" "src/A.fs" "10 lines" "alpha"
                          toolEntry "t2" "Search" "Terminal" "4 hits" "beta"
                          toolEntry "t3" "Edit" "src/B.fs" "ok" "gamma" ]

                    let unicodeRows = TranscriptState().SetEntries(entries).Layout(80, 20).Rows
                    let unicodeText = unicodeRows |> Array.map (rowText 80)

                    Expect.isTrue
                        (unicodeText
                         |> Array.exists (fun s -> s.StartsWith("╭─ ", StringComparison.Ordinal)))
                        "spine group opens with ╭─"

                    Expect.isTrue
                        (unicodeText
                         |> Array.exists (fun s -> s.StartsWith("├─ ", StringComparison.Ordinal)))
                        "interior spine node uses ├─"

                    Expect.isTrue
                        (unicodeText
                         |> Array.exists (fun s -> s.StartsWith("╰─ ", StringComparison.Ordinal)))
                        "spine group closes with ╰─"

                    let firstRowCells = unicodeRows[0].VisibleCells(0, 3) |> Seq.toList

                    Expect.isTrue
                        (firstRowCells
                         |> List.forall (fun (_, cell) -> cell.sourceStart < 0 && cell.copyText = ""))
                        "spine glyphs stay excluded from source-based copying"

                    let singletonUnicode =
                        TranscriptState().SetEntries([ List.head entries ]).Layout(80, 20).Rows
                        |> Array.map (rowText 80)

                    Expect.isTrue
                        (singletonUnicode
                         |> Array.exists (fun s -> s.StartsWith("╶─ ", StringComparison.Ordinal)))
                        "isolated tool entry uses ╶─ single cap"

                testCase "fuzzy command ranking and Ctrl+P omni-palette preserve composer draft"
                <| fun () ->
                    let choice name =
                        { name = name
                          description = name
                          disabledReason = None
                          action = name }

                    let choices =
                        [ choice "Model"; choice "Sessions"; choice "Rewind"; choice "Status" ]

                    let ssMatches = CommandCompletion.filterChoices "ss" choices
                    Expect.isNonEmpty ssMatches "subsequence ss matches sessions"
                    Expect.equal ssMatches[0].name "Sessions" "ss ranks sessions first"

                    let rwMatches = CommandCompletion.filterChoices "rw" choices

                    Expect.equal (rwMatches |> List.tryHead |> Option.map _.name) (Some "Rewind") "rw matches rewind"

                    let modMatches = CommandCompletion.filterChoices "mod" choices

                    Expect.equal
                        (modMatches |> List.tryHead |> Option.map _.name)
                        (Some "Model")
                        "mod ranks prefix match"

                    let initial = ClientState.create (absolutePath "/project") "main"
                    let key = EditorKey.Message "main"

                    let drafted, _ =
                        ClientTransition.update
                            (ClientEvent.Act(ClientAction.SetEditor(key, TextEditor "unsent draft")))
                            initial

                    let opened, _ =
                        ClientTransition.update (ClientEvent.Act ClientAction.OpenOmniPalette) drafted

                    Expect.isSome opened.interaction.omniPalette "Ctrl+P opens omniPalette"

                    Expect.equal opened.focusOrigin.region FocusRegion.Omni "omni-palette captures modal focus"

                    Expect.equal
                        (ClientEditors.editor key "" opened).Text
                        "unsent draft"
                        "opening omni-palette leaves composer draft untouched"

                    let closed, _ =
                        ClientTransition.update (ClientEvent.Act ClientAction.CloseOmniPalette) opened

                    Expect.isNone closed.interaction.omniPalette "closing clears omniPalette"
                    Expect.equal closed.focusOrigin.region FocusRegion.Composer "closing restores composer focus"

                    Expect.equal
                        (ClientEditors.editor key "" closed).Text
                        "unsent draft"
                        "closing omni-palette retains composer draft"

                    let literalState, _ =
                        makeState (makeSession SessionRunState.Idle 0L None None None 200000L) []
                        |> ClientTransition.update (
                            ClientEvent.Act(ClientAction.SetEditor(key, TextEditor "/etc/hosts\\"))
                        )

                    let afterSubmit, submitEffects =
                        ClientTransition.update (ClientEvent.Act ClientAction.ComposerEnter) literalState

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

                testCase "74ch vocal lane dynamic envelope spine compacted seam and rewind scrub"
                <| fun () ->
                    let longProse = String.replicate 25 "word "
                    let longCode = "```text\n" + String.replicate 22 "code " + "\n```"

                    let assistantEntry =
                        { id = "asst-lane"
                          kind = TranscriptKind.AssistantMessage
                          summary = TranscriptSummary.plain ""
                          text = longProse + "\n\n" + longCode
                          state = ItemState.Complete
                          complete = true
                          expanded = false }

                    let laneRows = TranscriptState().SetEntries([ assistantEntry ]).Layout(110, 20).Rows

                    let proseRows =
                        laneRows |> Array.filter (fun r -> r.style = Prose && r.text.Trim() <> "")

                    let codeRows = laneRows |> Array.filter (fun r -> r.style = Code)

                    Expect.all
                        proseRows
                        (fun r -> r.DisplayWidth <= 76)
                        "AssistantMessage prose wraps within 74ch Vocal Lane (+2 indent)"

                    Expect.exists
                        codeRows
                        (fun r -> r.DisplayWidth > 80)
                        "Code blocks retain full viewport width beyond the 74ch prose lane"

                    let sixLines = [ 1..6 ] |> List.map (sprintf "trace line %d") |> String.concat "\n"

                    let activeReasoning =
                        { id = "r-live"
                          kind = TranscriptKind.Reasoning
                          summary = TranscriptSummary.plain "Thinking"
                          text = sixLines
                          state = ItemState.Streaming
                          complete = false
                          expanded = false }

                    let liveRows =
                        TranscriptState().SetEntries([ activeReasoning ]).Layout(80, 20).Rows
                        |> Array.map (rowText 80)

                    Expect.equal liveRows.Length 6 "active unexpanded Reasoning shows header + omission + 4 tail lines"
                    Expect.stringContains liveRows[1] "2 earlier lines" "omission row reports hidden earlier lines"
                    Expect.stringContains liveRows[2] "⋮ trace line 3" "rolling window starts at line 3 with ⋮ trace"
                    Expect.stringContains liveRows[5] "⋮ trace line 6" "rolling window ends at latest line 6"

                    let completedReasoning =
                        { activeReasoning with
                            complete = true
                            state = ItemState.Complete }

                    let foldedRows =
                        TranscriptState().SetEntries([ completedReasoning ]).Layout(80, 20).Rows
                        |> Array.map (rowText 80)

                    Expect.equal foldedRows.Length 1 "completed unexpanded Reasoning folds to a single summary row"
                    Expect.stringContains foldedRows[0] "▸ Thinking" "folded Reasoning displays disclosure marker"

                    let compacted =
                        { id = "comp-1"
                          kind = TranscriptKind.Compacted
                          summary = TranscriptSummary.plain "Context compacted · through #12"
                          text = "Conversation summary through position 12.\nRetained architecture notes."
                          state = ItemState.Complete
                          complete = true
                          expanded = false }

                    let userAfter =
                        { id = "u-after"
                          kind = TranscriptKind.UserMessage
                          summary = TranscriptSummary.plain ""
                          text = "Next prompt"
                          state = ItemState.Complete
                          complete = true
                          expanded = false }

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
                                Background = palette.Surface }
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

                    let commandNames = ClientCommands.registry |> List.map _.name
                    Expect.isFalse (List.contains "Preferences" commandNames) "pruned Preferences command"
                    Expect.isFalse (List.contains "Connection setup" commandNames) "pruned Connection setup command" ] ]
