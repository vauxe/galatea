module Galatea.App.TuiRedesignTests

open System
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

let private makeSession state tokensCharged budgetLimit balance estimatedTokens windowTokens : SessionSnapshot =
    { session = "sess-01"
      selector = "sess-01"
      title = Some "Alpha task"
      preview = ""
      parent = None
      state = state
      goal = None
      binding =
        { model = "claude-sonnet"
          reasoning_effort = Some "high"
          workdir = absolutePath "/project"
          tools = [] }
      question = None
      budget_owner = "sess-01"
      budget_limit = budgetLimit
      balance = balance
      instance = "inst-1"
      revision = 1L
      history_position = 0L
      path_position = 0L
      active_calls = []
      tokens_charged = tokensCharged
      blocked_calls = []
      running_calls = if state = SessionRunState.Working then 1 else 0
      context =
        { estimated_tokens = estimatedTokens
          window_tokens = windowTokens } }

let private makeState (session: SessionSnapshot) (calls: CallSnapshot list) (items: ClientItem list) =
    let workdir = absolutePath "/project"
    let baseState = ClientState.create workdir "main"
    let conversation = baseState.conversations["main"]

    let itemMap = items |> List.map (fun item -> item.id, item) |> Map.ofList
    let callMap = calls |> List.map (fun call -> call.call, call) |> Map.ofList

    { baseState with
        connected = true
        sessionInstance = Some session.instance
        sessions = Map.ofList [ session.session, session ]
        calls = callMap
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
            new CellFrame(request.Columns, request.Rows)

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
    let element = avatar.RenderStage(width, height, palette)
    let buffer = CellBuffer(width, height)

    let bounds =
        { X = 0
          Y = 0
          Width = width
          Height = height }

    match element.Node with
    | Canvas spec -> spec.Draw(Painter(buffer, bounds, bounds))
    | _ -> failtest "Expected AvatarView.RenderStage to return a Canvas element"

    seq {
        for y in 0 .. height - 1 do
            yield buffer.RowText y
    }
    |> String.concat "\n"

let tests =
    testList
        "tui redesign"
        [ testList
              "unit"
              [ testCase "TUI-01 native-background surface hierarchy contrast SelectionTint and CellBuffer Dim"
                <| fun () ->
                    let cases =
                        [ "Auto dark", Some(18uy, 20uy, 26uy)
                          "Auto nord-dark", Some(46uy, 52uy, 64uy)
                          "Auto light", Some(248uy, 249uy, 250uy) ]

                    for label, bg in cases do
                        let palette =
                            TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor bg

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

                testCase "TUI-02 north-star top ribbon horizon gauge zero-state silence and zero USD"
                <| fun () ->
                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor (Some(18uy, 20uy, 26uy))

                    let idleZero =
                        makeState (makeSession SessionRunState.Idle 0L None (Some 500000L) (Some 850L) 1000L) [] []

                    let ribbon = ClientChrome.topRibbonSpans palette 96 idleZero |> spanText
                    let horizon = ClientChrome.horizonSpans palette 96 0 false idleZero |> spanText

                    Expect.stringContains ribbon "◇ Alpha task" "top ribbon displays VFD emblem and session identity"
                    Expect.stringContains ribbon "project" "top ribbon displays project directory"

                    Expect.isFalse
                        (ribbon.Contains("Idle", StringComparison.OrdinalIgnoreCase))
                        "top ribbon is silent when idle"

                    Expect.isFalse (ribbon.Contains("$", StringComparison.Ordinal)) "top ribbon emits no USD"

                    Expect.stringContains horizon "85%" "horizon renders context gauge percentage"
                    Expect.stringContains horizon "╫" "horizon renders 75% compaction threshold tick"
                    Expect.stringContains horizon "claude-sonnet" "horizon displays active model"
                    Expect.stringContains horizon "effort high" "horizon displays reasoning effort"

                    let childSession =
                        { makeSession SessionRunState.Working 0L None None None 1000L with
                            session = "child-01"
                            selector = "child-01"
                            title = Some "Verifier"
                            parent = Some "sess-01" }

                    let withSubagent =
                        { idleZero with
                            sessions = idleZero.sessions.Add("child-01", childSession) }

                    Expect.stringContains
                        (ClientChrome.topRibbonSpans palette 120 withSubagent |> spanText)
                        "◈ 1 subagent"
                        "top ribbon surfaces active child Session count"

                    Expect.isFalse
                        (horizon.Contains("0 tok", StringComparison.Ordinal))
                        "zero unbudgeted tokens stay silent"

                    Expect.isFalse
                        (horizon.Contains("$", StringComparison.Ordinal))
                        "horizon emits no USD despite balance"

                    let metered =
                        makeState
                            (makeSession SessionRunState.Working 1240L (Some 50000L) (Some 500000L) (Some 850L) 1000L)
                            []
                            []

                    let meteredHorizon =
                        ClientChrome.horizonSpans palette 96 1 false metered |> spanText

                    Expect.stringContains meteredHorizon "1.2k/50k tok" "horizon formats token usage and budget"

                    Expect.isFalse
                        (meteredHorizon.Contains("$", StringComparison.Ordinal))
                        "metered horizon omits currency"

                    let activeHorizon = ClientChrome.horizonSpans palette 96 1 true metered |> spanText

                    Expect.stringContains
                        activeHorizon
                        "Working"
                        "horizon shows live pulse when main activity is hidden"

                    let historyGap =
                        makeState
                            { makeSession SessionRunState.Idle 0L None None (Some 100L) 1000L with
                                history_position = 5L }
                            []
                            []

                    let gapRibbon = ClientChrome.topRibbonSpans palette 96 historyGap |> spanText
                    Expect.stringContains gapRibbon "History gap" "top ribbon shows history sync gap badge"

                    let noEffortSession = makeSession SessionRunState.Idle 0L None None None 1000L

                    let idleSilent =
                        makeState
                            { noEffortSession with
                                binding =
                                    { noEffortSession.binding with
                                        reasoning_effort = None } }
                            []
                            []

                    Expect.isFalse
                        ((ClientChrome.horizonSpans palette 96 0 false idleSilent |> spanText).Contains("effort"))
                        "horizon stays free of effort label when reasoning effort is unset"

                    Expect.stringContains
                        (ClientBottomPane.supporting 80 idleZero).text
                        "/ commands"
                        "supporting row advertises / commands"

                testCase "TUI-03 connected tabular audit spine renders Unicode and SimpleSymbols without copy pollution"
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

                    let asciiRows =
                        TranscriptState().SetEntries(entries).SetSimpleSymbols(true).Layout(80, 20).Rows
                        |> Array.map (rowText 80)

                    Expect.isTrue
                        (asciiRows
                         |> Array.exists (fun s -> s.StartsWith("+- ", StringComparison.Ordinal)))
                        "SimpleSymbols uses +- for spine bounds"

                    Expect.isTrue
                        (asciiRows
                         |> Array.exists (fun s -> s.StartsWith("|- ", StringComparison.Ordinal)))
                        "SimpleSymbols uses |- for middle spine rows"

                    let singletonUnicode =
                        TranscriptState().SetEntries([ List.head entries ]).Layout(80, 20).Rows
                        |> Array.map (rowText 80)

                    Expect.isTrue
                        (singletonUnicode
                         |> Array.exists (fun s -> s.StartsWith("╶─ ", StringComparison.Ordinal)))
                        "isolated tool entry uses ╶─ single cap"

                testCase "TUI-04 fuzzy command ranking and Ctrl+P omni-palette preserve composer draft"
                <| fun () ->
                    let choice name =
                        { name = name
                          description = name
                          disabledReason = None
                          run = ignore }

                    let choices =
                        [ choice "Model"; choice "Sessions"; choice "Rewind"; choice "Status" ]

                    let ssMatches = CommandCompletion.FilterChoices("ss", choices)
                    Expect.isNonEmpty ssMatches "subsequence ss matches sessions"
                    Expect.equal ssMatches[0].name "Sessions" "ss ranks sessions first"

                    let rwMatches = CommandCompletion.FilterChoices("rw", choices)

                    Expect.equal (rwMatches |> Array.tryHead |> Option.map _.name) (Some "Rewind") "rw matches rewind"

                    let modMatches = CommandCompletion.FilterChoices("mod", choices)

                    Expect.equal
                        (modMatches |> Array.tryHead |> Option.map _.name)
                        (Some "Model")
                        "mod ranks prefix match"

                    let initial = ClientState.create (absolutePath "/project") "main"
                    let key = EditorKey.Message "main"

                    let drafted, _ =
                        ClientTransition.update
                            120
                            36
                            (ClientEvent.Act(ClientAction.SetEditor(key, TextEditor "unsent draft")))
                            initial

                    let opened, _ =
                        ClientTransition.update 120 36 (ClientEvent.Act ClientAction.OpenOmniPalette) drafted

                    Expect.isSome opened.interaction.omniPalette "Ctrl+P opens omniPalette"

                    Expect.equal opened.focusOrigin.region FocusRegion.Omni "omni-palette captures modal focus"

                    Expect.equal
                        (ClientEditors.editor key "" opened).Text
                        "unsent draft"
                        "opening omni-palette leaves composer draft untouched"

                    let closed, _ =
                        ClientTransition.update 120 36 (ClientEvent.Act ClientAction.CloseOmniPalette) opened

                    Expect.isNone closed.interaction.omniPalette "closing clears omniPalette"
                    Expect.equal closed.focusOrigin.region FocusRegion.Composer "closing restores composer focus"

                    Expect.equal
                        (ClientEditors.editor key "" closed).Text
                        "unsent draft"
                        "closing omni-palette retains composer draft"

                    let literalState, _ =
                        makeState (makeSession SessionRunState.Idle 0L None None None 200000L) [] []
                        |> ClientTransition.update
                            120
                            36
                            (ClientEvent.Act(ClientAction.SetEditor(key, TextEditor "/etc/hosts\\")))

                    let afterSubmit, submitEffects =
                        ClientTransition.update 120 36 (ClientEvent.Act ClientAction.SubmitComposer) literalState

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

                testCase "TUI-05 zero-modal spatial architecture separates docked gates and responsive right drawers"
                <| fun () ->
                    for gatePanel in [ PanelKind.Question; PanelKind.Rewind; PanelKind.Rename; PanelKind.Close ] do
                        Expect.equal
                            (TerminalLayout.panelSurface gatePanel)
                            PanelSurface.DockedGate
                            (sprintf "%A opens as inline DockedGate" gatePanel)

                    Expect.equal
                        (TerminalLayout.panelSurface PanelKind.Reference)
                        PanelSurface.ReferencePopup
                        "Reference uses composer popup"

                    for drawerPanel in [ PanelKind.Reader; PanelKind.Files; PanelKind.Changes; PanelKind.References ] do
                        Expect.isTrue
                            (TerminalLayout.isRightDrawer drawerPanel)
                            (sprintf "%A opens in responsive RightDrawer without centered modal" drawerPanel)

                    for sheetPanel in
                        [ PanelKind.Call
                          PanelKind.Item
                          PanelKind.Diagnostics
                          PanelKind.Sessions
                          PanelKind.Settings
                          PanelKind.Model
                          PanelKind.Help
                          PanelKind.Goal
                          PanelKind.Tools
                          PanelKind.Status
                          PanelKind.Budget
                          PanelKind.Search
                          PanelKind.Notice
                          PanelKind.Setup ] do
                        Expect.isTrue
                            (TerminalLayout.isBottomSheet sheetPanel)
                            (sprintf "%A opens as centered inline BottomSheet replacing composer" sheetPanel)

                    let wide = TerminalLayout.calculate 120 36 1 true false false false

                    match wide.drawerColumns with
                    | Some w ->
                        Expect.isGreaterThanOrEqual w 42 "wide right drawer reserves readable width"
                        Expect.isLessThanOrEqual w 68 "wide right drawer caps width"
                    | None -> failtest "expected RightDrawer columns at 120x36"

                    Expect.isFalse
                        (TerminalLayout.coversConversation wide (Some PanelKind.Reader))
                        "wide reader drawer shares space beside conversation"

                    Expect.isFalse
                        (TerminalLayout.coversConversation wide (Some PanelKind.Files))
                        "wide files drawer does not cover conversation"

                    Expect.isTrue
                        (TerminalLayout.coversConversation wide (Some PanelKind.Settings))
                        "BottomSheet settings replaces composer and footer while keeping conversation above"

                    Expect.isFalse
                        (TerminalLayout.coversConversation wide (Some PanelKind.Rewind))
                        "docked Rewind bar keeps conversation timeline visible"

                    let medium = TerminalLayout.calculate 96 36 1 true false false false

                    Expect.isNone
                        medium.drawerColumns
                        "sub-108 columns fall back from split drawer to full-height sheet"

                    Expect.isTrue
                        (TerminalLayout.coversConversation medium (Some PanelKind.Reader))
                        "narrow reader sheet covers conversation"

                    Expect.isTrue
                        (TerminalLayout.coversConversation medium (Some PanelKind.Files))
                        "narrow drawer sheet covers conversation"

                testCase
                    "TUI-06 dockable avatar stage co-reading breakpoints Braille oscilloscope and conflict-free shortcuts"
                <| fun () ->
                    match TerminalLayout.avatarStageLayout 120 30 12 true with
                    | AvatarLayout.LeftStage cols ->
                        Expect.isGreaterThanOrEqual cols 28 "LeftStage uses readable stage width"
                    | other -> failtestf "expected LeftStage at 120x30, got %A" other

                    match TerminalLayout.avatarStageLayoutForPanel 140 32 12 true (Some PanelKind.Files) with
                    | AvatarLayout.LeftStage cols ->
                        Expect.isTrue
                            (cols >= 24 && cols <= 28)
                            "ultra-wide RightDrawer keeps compact portrait co-reading LeftStage"
                    | other -> failtestf "expected compact LeftStage at 140x32 with Files drawer, got %A" other

                    Expect.equal
                        (TerminalLayout.avatarStageLayoutForPanel 120 32 12 true (Some PanelKind.Files))
                        AvatarLayout.Hidden
                        "sub-132 RightDrawer hides stage to preserve conversation and drawer room"

                    for state in
                        [ ChoreographyState.Idle
                          ChoreographyState.Thinking
                          ChoreographyState.Tool
                          ChoreographyState.Streaming
                          ChoreographyState.Question
                          ChoreographyState.Failed ] do
                        let braille = OscilloscopeView.compactStrip false state 3

                        Expect.isTrue
                            (braille |> Seq.exists (fun ch -> int ch >= 0x2800 && int ch <= 0x28FF))
                            (sprintf "%A compactStrip renders Braille waveform" state)

                        Expect.equal
                            braille
                            (OscilloscopeView.compactStrip false state 3)
                            (sprintf "%A Braille waveform is deterministic for pulseFrame" state)

                        let ascii = OscilloscopeView.compactStrip true state 3

                        Expect.isTrue
                            (ascii |> Seq.forall (fun ch -> int ch < 128))
                            (sprintf "%A SimpleSymbols compactStrip stays strictly ASCII" state)

                    Expect.equal
                        (TerminalLayout.avatarStageLayout 80 28 12 true)
                        (AvatarLayout.TopCameo 14)
                        "medium viewport docks capped TopCameo"

                    Expect.equal
                        (TerminalLayout.avatarStageLayout 50 24 12 true)
                        AvatarLayout.Hidden
                        "narrow viewport hides avatar cleanly"

                    Expect.equal
                        (TerminalLayout.avatarStageLayout 120 30 12 false)
                        AvatarLayout.Hidden
                        "disabled avatar stays hidden"

                    Expect.equal
                        (TerminalLayout.avatarStageLayoutForMode AvatarStageMode.Cinema 160 48 12 true false None)
                        (AvatarLayout.TopCameo 36)
                        "Cinema stage allocates 75% viewport height above dialog bar"

                    Expect.equal
                        (TerminalLayout.avatarStageLayoutForMode AvatarStageMode.Full 160 48 12 true false None)
                        AvatarLayout.FullStage
                        "Full stage claims entire terminal when no panel or omni palette is active"

                    Expect.isTrue
                        (match
                            TerminalLayout.avatarStageLayoutForMode AvatarStageMode.Full 160 48 12 true true None
                         with
                         | AvatarLayout.LeftStage _ -> true
                         | _ -> false)
                        "Full stage yields back to Split when Ctrl+P omni palette opens"

                    let options =
                        { Model = "synthetic.pmx"
                          Toons = None
                          Materials = None
                          Motion = None
                          Font = None
                          Graphics = AvatarGraphics.Off
                          Glyphs = AvatarGlyphMode.Full
                          Layout = AvatarStageMode.Split
                          Gpu = None
                          Lighting = AvatarLighting.Studio
                          RenderFps = 60.
                          OutputFps = 60. }

                    use renderer = stubRenderer ()
                    use avatar = new AvatarView(options, renderer, ignore)

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor (Some(18uy, 20uy, 26uy))

                    let idleState =
                        makeState (makeSession SessionRunState.Idle 0L None None None 1000L) [] []

                    avatar.Publish(36, 20, idleState)
                    Expect.equal avatar.Choreography "Idle" "idle snapshot maps to Idle choreography"

                    let toolCall: CallSnapshot =
                        { session = "sess-01"
                          call = "call-1"
                          target = CallTargetView.Tool "grep"
                          state = CallRunState.Running
                          sequence = 1L
                          arguments = None
                          result = None
                          problem = None
                          summary = None
                          approval = None }

                    let toolState =
                        makeState (makeSession SessionRunState.Working 0L None None None 1000L) [ toolCall ] []

                    avatar.Publish(36, 20, toolState)
                    Expect.equal avatar.Choreography "Tool" "running tool maps to Tool choreography"

                    let thinkingCall =
                        { toolCall with
                            target = CallTargetView.Model }

                    let thinkingState =
                        makeState (makeSession SessionRunState.Working 0L None None None 1000L) [ thinkingCall ] []

                    avatar.Publish(36, 20, thinkingState)
                    Expect.equal avatar.Choreography "Thinking" "model call maps to Thinking choreography"

                    let questionSession =
                        { makeSession SessionRunState.Waiting 0L None None None 1000L with
                            question =
                                Some
                                    { id = "q1"
                                      text = "Continue?"
                                      options = [ "Yes" ] } }

                    avatar.Publish(36, 20, makeState questionSession [] [])
                    Expect.equal avatar.Choreography "Question" "pending question maps to Question choreography"

                    let streamItem =
                        { id = "asst-1"
                          kind = ItemKind.Assistant
                          label = "Assistant"
                          tool = None
                          textContent = ClientText.Complete "Hello"
                          source = ClientItemSource.Local
                          state = ItemState.Streaming
                          call = Some "call-1"
                          turn = Some "turn-1"
                          record = None
                          arguments = None
                          summary = None
                          parts = []
                          availability = None
                          partCount = None
                          fullText = Map.empty
                          contentSlices = Map.empty
                          metadata = None }

                    avatar.Publish(
                        36,
                        20,
                        makeState
                            (makeSession SessionRunState.Working 0L None None None 1000L)
                            [ thinkingCall ]
                            [ streamItem ]
                    )

                    Expect.equal
                        avatar.Choreography
                        "Streaming"
                        "streaming assistant text maps to Streaming choreography"

                    avatar.Publish(36, 20, makeState (makeSession SessionRunState.Failed 0L None None None 1000L) [] [])
                    Expect.equal avatar.Choreography "Failed" "failed session maps to Failed choreography"

                    let beforeHud = renderStageBuffer avatar 36 20 palette

                    Expect.isFalse
                        (beforeHud.Contains("GALATEA / AVATAR", StringComparison.Ordinal))
                        "stage is HUD-free by default"

                    avatar.CycleStage()
                    Expect.equal avatar.StageMode AvatarStageMode.Cinema "CycleStage advances Split to Cinema"

                    avatar.ToggleHelp()
                    let afterHud = renderStageBuffer avatar 36 20 palette
                    Expect.stringContains afterHud "GALATEA / AVATAR" "HUD toggle displays stage diagnostics"

                testCase "TUI-07 74ch vocal lane dynamic envelope spine compacted seam and rewind scrub"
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

                testCase
                    "TUI-08 hardware keycap buttons contrast on Surface drawers and Settings sub-deck stays unified"
                <| fun () ->
                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor (Some(18uy, 20uy, 26uy))

                    let uiTheme = TerminalTheme.theme false palette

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
                        palette.FloatingSurface
                        "button inside a Surface drawer elevates onto FloatingSurface pill"

                    Expect.equal
                        buffer[1, 0].Style.Foreground
                        palette.Accent
                        "unfocused keycap label uses Accent foreground"

                    let commandNames = ClientCommands.registry |> List.map _.name
                    Expect.isFalse (List.contains "Preferences" commandNames) "pruned Preferences command"
                    Expect.isFalse (List.contains "Connection setup" commandNames) "pruned Connection setup command" ] ]
