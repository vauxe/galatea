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
              [ testCase "TUI-01 five-tier surface hierarchy contrast SelectionTint and CellBuffer Dim"
                <| fun () ->
                    let cases =
                        [ "Auto dark", ClientAppearance.Auto, Some(18uy, 20uy, 26uy)
                          "Auto light", ClientAppearance.Auto, Some(248uy, 249uy, 250uy)
                          "HighContrastDark", ClientAppearance.HighContrastDark, None
                          "HighContrastLight", ClientAppearance.HighContrastLight, None ]

                    for label, appearance, bg in cases do
                        let palette =
                            TerminalTheme.createForPreferences
                                { ClientPreferences.defaults with
                                    appearance = appearance }
                                TrueColor
                                bg

                        let canvasBg =
                            if palette.Background = Color.Default then
                                palette.Scrim
                            else
                                palette.Background

                        Expect.notEqual canvasBg palette.RecessedWell (sprintf "%s has distinct RecessedWell" label)

                        Expect.notEqual canvasBg palette.Surface (sprintf "%s has distinct Surface" label)

                        Expect.notEqual
                            palette.Surface
                            palette.FloatingSurface
                            (sprintf "%s has distinct FloatingSurface" label)

                        Expect.isGreaterThanOrEqual
                            (TerminalTheme.contrast palette.Foreground canvasBg)
                            4.5
                            (sprintf "%s primary text on canvas background meets AA" label)

                        Expect.isGreaterThanOrEqual
                            (TerminalTheme.contrast palette.Foreground palette.FloatingSurface)
                            4.5
                            (sprintf "%s primary text on FloatingSurface meets AA" label)

                        Expect.isGreaterThanOrEqual
                            (TerminalTheme.contrast palette.Error palette.FloatingSurface)
                            4.5
                            (sprintf "%s Error on FloatingSurface keeps readable contrast" label)

                        let selectedKeyword =
                            TerminalTheme.selectionStyle palette (TerminalTheme.foreground palette.Keyword)

                        Expect.isFalse
                            (selectedKeyword.Attributes.HasFlag TextAttributes.Reverse)
                            (sprintf "%s selection uses translucent wash instead of reverse-video" label)

                        Expect.isGreaterThanOrEqual
                            (TerminalTheme.contrast selectedKeyword.Foreground selectedKeyword.Background)
                            4.5
                            (sprintf "%s selected syntax keeps readable contrast" label)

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

                    Expect.stringContains ribbon "Alpha task" "top ribbon displays session identity"
                    Expect.stringContains ribbon "project" "top ribbon displays project directory"

                    Expect.isFalse
                        (ribbon.Contains("Idle", StringComparison.OrdinalIgnoreCase))
                        "top ribbon is silent when idle"

                    Expect.isFalse (ribbon.Contains("$", StringComparison.Ordinal)) "top ribbon emits no USD"

                    Expect.stringContains horizon "85%" "horizon renders context gauge percentage"
                    Expect.stringContains horizon "claude-sonnet" "horizon displays active model"
                    Expect.stringContains horizon "effort high" "horizon displays reasoning effort"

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
                        "Ctrl+P commands"
                        "supporting row advertises Ctrl+P commands"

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

                testCase "TUI-05 spatial architecture separates docked gate responsive right drawer and centered modal"
                <| fun () ->
                    Expect.equal
                        (TerminalLayout.panelSurface PanelKind.Question)
                        PanelSurface.DockedGate
                        "Question uses docked gate deck"

                    Expect.equal
                        (TerminalLayout.panelSurface PanelKind.Reference)
                        PanelSurface.ReferencePopup
                        "Reference uses composer popup"

                    for drawerPanel in
                        [ PanelKind.Reader
                          PanelKind.Files
                          PanelKind.Changes
                          PanelKind.Call
                          PanelKind.Item
                          PanelKind.Diagnostics ] do
                        Expect.isTrue
                            (TerminalLayout.isRightDrawer drawerPanel)
                            (sprintf "%A opens in responsive RightDrawer" drawerPanel)

                    for modalPanel in
                        [ PanelKind.Sessions
                          PanelKind.Rewind
                          PanelKind.Settings
                          PanelKind.Preferences
                          PanelKind.Rename
                          PanelKind.Model
                          PanelKind.Help ] do
                        Expect.isTrue
                            (TerminalLayout.isCenteredModal modalPanel)
                            (sprintf "%A opens as CenteredModal" modalPanel)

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
                        "settings modal covers conversation"

                    let medium = TerminalLayout.calculate 96 36 1 true false false false
                    Expect.isNone medium.drawerColumns "sub-108 columns fall back from split drawer to centered modal"

                    Expect.isTrue
                        (TerminalLayout.coversConversation medium (Some PanelKind.Reader))
                        "narrow reader fallback covers conversation"

                    Expect.isTrue
                        (TerminalLayout.coversConversation medium (Some PanelKind.Files))
                        "narrow drawer fallback covers conversation"

                testCase "TUI-06 dockable avatar stage breakpoints state choreography and F9 HUD toggle"
                <| fun () ->
                    match TerminalLayout.avatarStageLayout 120 30 12 true with
                    | AvatarLayout.LeftStage cols ->
                        Expect.isGreaterThanOrEqual cols 28 "LeftStage uses readable stage width"
                    | other -> failtestf "expected LeftStage at 120x30, got %A" other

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

                    let options =
                        { Model = "synthetic.pmx"
                          Toons = None
                          Materials = None
                          Motion = None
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

                    let bindings = Bindings(stubFocusControl ())
                    avatar.BindShortcuts(bindings, Set.empty)

                    match bindings.TryFind(KeyPress.Of(Key.Function 9)) with
                    | Some toggle -> toggle ()
                    | None -> failtest "Expected F9 HUD toggle binding"

                    let afterHud = renderStageBuffer avatar 36 20 palette
                    Expect.stringContains afterHud "GALATEA / AVATAR" "F9 toggles stage HUD diagnostics" ] ]
