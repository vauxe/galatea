module Galatea.App.MilestoneOneTests

open System
open System.Collections.Generic
open System.IO
open Expecto
open Galatea.App
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private apply event state =
    ClientTransition.update 0L event state |> fst

let private act action = apply (ClientEvent.Act action)

let private clock now state =
    ClientTransition.update now ClientEvent.Tick state |> fst

let private note notification =
    apply (ClientEvent.Received notification)

let private spansText spans =
    spans |> List.map (fun (span: Span) -> span.Text) |> String.concat ""

let private palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

let private session =
    { session = "s"
      selector = "s"
      title = Some "Test"
      preview = ""
      parent = None
      root = "s"
      profile = None
      workspace_write = None
      instance = "host"
      head = None
      state = SessionRunState.Idle
      stepping = false
      question = None
      binding =
        { provider = Some "custom-provider"
          model = "Custom/Model-ID"
          reasoning_effort = Some "high"
          workdir = "/project"
          tools = []
          permission_mode = SessionPermissionMode.Auto }
      budget_limit = None
      tokens_charged = 12000L
      context =
        { estimated_tokens = Some 18000L
          window_tokens = 100000L } }

let private ready () =
    ClientState.create "/project" "s" |> note (Notification.Session session)

let private typeText text state =
    act (ClientAction.SetEditor(ClientState.composerKey state, TextEditor text)) state

let private running () =
    ready ()
    |> clock 1000L
    |> note (
        Notification.Session
            { session with
                state = SessionRunState.Running
                stepping = true }
    )

let private renderWith dispatch width height avatar (state: ClientSnapshot) =
    let state = ClientPresentation.present (Set.singleton state.selected) None state

    let state =
        if avatar then
            { state with
                interaction =
                    { state.interaction with
                        avatar =
                            Some(AvatarInteraction.create (AvatarSettingFields.defaultsForModel "/tmp/m1-avatar.pmx")) } }
        else
            state

    let element =
        TerminalClientView.render
            { columns = width
              lines = height
              palette = palette
              pulse = 0
              dispatch = dispatch



              terminalLink = None
              nextCompanionDisplay = fun display -> display.Next
              nextCompanionCharacter = None
              renderAvatar =
                if avatar then
                    Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None))
                else
                    None }
            state

    let bounds =
        { X = 0
          Y = 0
          Width = width
          Height = height }

    let arranged =
        UiLayout.arrange UiViewState.Empty state.interaction.terminal.FocusedKey element bounds bounds

    let prepared = UiPrepare.update UiViewState.Empty arranged
    let buffer = CellBuffer(width, height)

    UiDraw.draw
        (TerminalTheme.theme palette)
        prepared
        state.interaction.terminal.FocusedKey
        (HashSet<Arranged>(HashIdentity.Reference))
        ValueNone
        Style.Default
        buffer
        arranged
    |> ignore

    buffer, arranged

let private render width height avatar state =
    renderWith ignore width height avatar state

let private configured (node: Arranged) =
    let focus =
        { new IFocusControl with
            member _.FocusNext() = ()
            member _.FocusPrevious() = ()
            member _.FocusVertical _ = ()
            member _.FocusHorizontal _ = ()
            member _.Focus _ = () }

    let bindings = Bindings(focus, node.Bounds)

    for configure in node.Element.Configure do
        configure bindings

    bindings

let private bounds key arranged =
    UiLayout.tryFind (fun node -> node.Element.Key = key) arranged
    |> Option.map _.Bounds
    |> Option.defaultWith (fun () -> failtestf "Missing control %s" key)

let private textEntry text =
    { id = "body"
      kind = TranscriptKind.AssistantMessage
      summary = TranscriptSummary.plain ""
      text = text
      readFailed = false
      state = ItemState.Streaming
      complete = false
      expanded = true }

let private tool id name subject =
    ((ClientConversations.item id ItemKind.Tool name "output" ClientItemSource.Local ItemState.Complete)
     |> ClientItem.toolIdentity (Some(ToolIdentity.ofName name))
     |> ClientItem.summary (
         Some
             { action = name
               subject = Some subject
               outcome = None }
     ))

let tests =
    testList
        "milestone one"
        [ testList
              "unit"
              [ testCase "catalog only exports configured model IDs verbatim"
                <| fun () ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-m1-" + Guid.NewGuid().ToString("N"))

                    Directory.CreateDirectory root |> ignore

                    try
                        File.WriteAllText(
                            Path.Combine(root, "config.json"),
                            """{"providers":{"official":{"kind":"openai","key_env":"OPENAI_API_KEY"},"gateway":{"kind":"openai-compat","key_env":"GATEWAY_KEY","base_url":"https://example.invalid/v1"},"subscription":{"kind":"chatgpt"}},"model":{"provider":"gateway","model":"Vendor/Keep-MY-ID"},"classifier_model":{"provider":"official","model":"Custom-Review","max_tokens":1024}}"""
                        )

                        let loaded = Config.load root |> Result.defaultWith failtest

                        let settings =
                            ClientSettings.State(root, loaded).Get None |> Result.defaultWith failtest

                        Expect.equal
                            settings.provider_models
                            (Map.ofList
                                [ "official", [ "Custom-Review" ]
                                  "gateway", [ "Vendor/Keep-MY-ID" ]
                                  "subscription", [] ])
                            "no inferred OpenAI or internal catalog slugs"

                        Expect.equal
                            (Set.ofList settings.model_choices)
                            (set [ "Vendor/Keep-MY-ID"; "Custom-Review" ])
                            "global choices derive from the same explicit bindings"
                    finally
                        Directory.Delete(root, true)

                testCase "empty and tied searches rank alphabetically ignoring case"
                <| fun () ->
                    let choices =
                        [ "Zulu"; "beta"; "Alpha" ]
                        |> List.map (fun name ->
                            { name = name
                              description = "shared"
                              disabledReason = None
                              action = name })

                    for query in [ ""; "shared" ] do
                        Expect.equal
                            (CommandCompletion.filterChoices query choices |> List.map _.name)
                            [ "Alpha"; "beta"; "Zulu" ]
                            "equal scores use A-Z"

                testCase "slash hides unavailable commands but explicit names retain their refusal"
                <| fun () ->
                    let draft = ClientState.create "/project" "draft" |> typeText "/"

                    let matches state =
                        CommandSuggestions.slash state |> Option.get |> CommandCompletion.matches

                    Expect.isFalse
                        (matches draft |> List.exists (fun choice -> choice.name = "stop"))
                        "no idle stop command in browsing"

                    let typed = typeText "/stop" draft
                    Expect.isSome ((matches typed).Head.disabledReason) "explicit search explains the prerequisite"

                    let refused, effects =
                        ClientTransition.update 0L (ClientEvent.Act ClientAction.ComposerEnter) typed

                    Expect.equal (ClientState.composerEditor refused).Text "/stop" "refusal preserves exact input"
                    Expect.isSome refused.notice "the refusal is visible"

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Message _) -> true
                             | _ -> false))
                        "it never becomes chat"

                testCase "slash never contains model session or recovery quick actions"
                <| fun () ->
                    let state = ready () |> typeText "/Model"

                    let matches =
                        CommandSuggestions.slash state |> Option.get |> CommandCompletion.matches

                    Expect.isTrue
                        (matches
                         |> List.forall (fun choice ->
                             ClientCommands.registry
                             |> List.exists (fun command -> command.name = choice.name)))
                        "registry is the sole slash source"

                    Expect.isFalse
                        (matches
                         |> List.exists (fun choice -> choice.name.StartsWith("Model:", StringComparison.Ordinal)))
                        "model quick actions stay out"

                    let offline =
                        { ready () with connected = false } |> act ClientAction.ToggleOmniPalette

                    let omni =
                        CommandSuggestions.omni offline.interaction.omniPalette.Value offline
                        |> CommandCompletion.matches

                    Expect.equal omni.Head.action ClientAction.Reconnect "urgent recovery is pinned before A-Z browsing"

                testCase "bare btw prefills and a question submits directly"
                <| fun () ->
                    let prefilled = ready () |> typeText "/btw" |> act ClientAction.ComposerEnter

                    Expect.equal
                        (ClientState.composerEditor prefilled).Text
                        "/btw "
                        "bare selection reserves the argument"

                    Expect.isNone prefilled.panel "prefilling does not open a request"
                    let typed = typeText "/btw why this design?" prefilled

                    let sent, effects =
                        ClientTransition.update 0L (ClientEvent.Act ClientAction.ComposerEnter) typed

                    Expect.equal (ClientState.composerEditor sent).Text "" "sending clears only the accepted draft"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Btw(_, "s", "why this design?")) -> true
                             | _ -> false))
                        "typed argument is the exact side question"

                testCase "slash tray is borderless flush and at most eight rows"
                <| fun () ->
                    let state = ready () |> typeText "/"
                    let buffer, tree = render 120 40 false state
                    let tray = bounds "slash.tray" tree
                    let horizon = bounds "composer:horizon" tree
                    Expect.equal tray.X 0 "flush with the composer"
                    Expect.equal (tray.Y + tray.Height) horizon.Y "no floating gap"
                    Expect.equal tray.Height 8 "bounded browsing viewport"
                    Expect.isFalse ((buffer.RowText tray.Y).Contains "╭") "no boxed card"
                    Expect.stringContains (buffer.RowText tray.Y) "❯ /" "typographic slash cursor"

                testCase "explicit unavailable slash reasons are muted plain text"
                <| fun () ->
                    let buffer, tree =
                        ClientState.create "/project" "draft" |> typeText "/stop" |> render 100 24 false

                    let tray = bounds "slash.tray" tree
                    let row = buffer.RowText tray.Y
                    Expect.isFalse (row.Contains "Unavailable:") "no redundant prefix"
                    let x = row.IndexOf("Send a message", StringComparison.Ordinal)
                    Expect.isGreaterThanOrEqual x 0 "reason is visible"
                    Expect.equal buffer[x, tray.Y].Style.Foreground palette.Muted "inapplicability is quiet"

                testCase "omni remains centered modal with category badges and no slash prefixes"
                <| fun () ->
                    let state = ready () |> act ClientAction.ToggleOmniPalette
                    let buffer, tree = render 120 40 false state
                    let card = bounds OmniControl.Card.key tree
                    Expect.equal card.X ((120 - card.Width) / 2) "centered horizontally"
                    Expect.equal card.Y ((40 - card.Height) / 2) "centered vertically"

                    let screen =
                        [ for y in card.Y .. card.Y + card.Height - 1 -> buffer.RowText y ]
                        |> String.concat "\n"

                    Expect.stringContains screen "Command" "categories are present"
                    Expect.isFalse (screen.Contains "❯ /") "omni actions have no slash syntax"

                testCase "list selection uses an accent cursor and bold text with quiet headings"
                <| fun () ->
                    let list =
                        Ui.listBox
                            { Items = [ "Section"; "Choice" ]
                              SectionHeaders = set[0]
                              Dividers = Set.empty
                              ActivateOnClick = true
                              ValueColumns = []
                              ActiveWhenUnfocused = false
                              ViewKey = None
                              Selected = 1
                              OnFocus = ignore
                              OnActivate = ignore }
                        |> Ui.key "list"

                    let ansi =
                        TerminalTheme.createForCapabilities
                            { TerminalCapabilities.Unknown with
                                Background = Some(18uy, 20uy, 26uy)
                                Output =
                                    { TerminalCapabilities.Unknown.Output with
                                        ColorDepth = Palette16 } }

                    for palette in [ palette; TerminalTheme.createForBackground None; ansi ] do
                        let rect = { X = 0; Y = 0; Width = 30; Height = 2 }
                        let tree = UiLayout.arrange UiViewState.Empty "list" list rect rect
                        let buffer = CellBuffer(30, 2)

                        UiDraw.draw
                            (TerminalTheme.theme palette)
                            UiViewState.Empty
                            "list"
                            (HashSet<Arranged>(HashIdentity.Reference))
                            ValueNone
                            Style.Default
                            buffer
                            tree
                        |> ignore

                        Expect.equal buffer[2, 0].Style.Foreground palette.Muted "section headings stay muted"

                        Expect.isTrue
                            (buffer[2, 0].Style.Attributes.HasFlag TextAttributes.Bold)
                            "headings retain typographic weight"

                        Expect.equal buffer[0, 1].Text "❯" "crisp cursor"
                        Expect.equal buffer[0, 1].Style.Foreground palette.Accent "cursor carries the accent"

                        Expect.equal
                            buffer[2, 1].Style.Foreground
                            palette.Foreground
                            "selected text uses the foreground"

                        Expect.isTrue
                            (buffer[2, 1].Style.Attributes.HasFlag TextAttributes.Bold)
                            "selection uses weight"

                        if palette.SelectionTint = Color.Default then
                            Expect.equal
                                buffer[2, 1].Style.Background
                                Color.Default
                                "ANSI selection stays on native canvas"

                            Expect.isTrue
                                (buffer[2, 1].Style.Attributes.HasFlag TextAttributes.Reverse)
                                "ANSI selection has an inverse-text fallback"

                            Expect.isFalse
                                (buffer[29, 1].Style.Attributes.HasFlag TextAttributes.Reverse)
                                "fallback never inverts the whole row"
                        else
                            Expect.notEqual
                                buffer[2, 1].Style.Background
                                palette.Selection
                                "OSC 11 selection uses a subtle tint"

                testCase "native composer and its symmetric hairlines keep terminal background"
                <| fun () ->
                    let state = ready ()
                    let buffer, tree = render 100 24 false state
                    let editor = bounds ComposerControl.Editor.key tree
                    Expect.equal (bounds "composer:horizon" tree).Y (editor.Y - 1) "top frame hugs editor"

                    Expect.equal
                        (bounds "footer.supporting" tree).Y
                        (editor.Y + editor.Height)
                        "datum closes immediately below"

                    Expect.stringStarts
                        (buffer.RowText editor.Y)
                        "❯ Message Galatea"
                        "placeholder starts at the prompt width"

                    for y in editor.Y - 1 .. editor.Y + editor.Height do
                        for x in 0..99 do
                            Expect.equal buffer[x, y].Style.Background Color.Default "native canvas stays native"

                testCase "prompt color follows all four permission postures during idle and active work"
                <| fun () ->
                    for mode, color in
                        [ SessionPermissionMode.Auto, palette.Accent
                          SessionPermissionMode.Ask, palette.SecondaryAccent
                          SessionPermissionMode.Plan, palette.Attention
                          SessionPermissionMode.Bypass, palette.Error ] do
                        let state =
                            ready ()
                            |> note (
                                Notification.Session
                                    { session with
                                        binding =
                                            { session.binding with
                                                permission_mode = mode } }
                            )

                        let buffer, tree = render 100 24 false state
                        let editor = bounds ComposerControl.Editor.key tree
                        Expect.equal buffer[0, editor.Y].Style.Foreground color "posture is encoded at the prompt"

                    let buffer, tree = running () |> render 100 24 false

                    Expect.equal
                        buffer[0, (bounds ComposerControl.Editor.key tree).Y].Text
                        "❯"
                        "the busy composer keeps its input prompt"

                testCase "waiting follows the model step and ends when assistant text arrives"
                <| fun () ->
                    let state = running ()

                    let waiting state =
                        let reader = state.interaction.reader state.readerKey
                        ClientChrome.transcriptTip reader state

                    Expect.equal (waiting state) (Some "Waiting for model…") "the step starts with a waiting row"

                    Expect.equal
                        (waiting (clock 13000L state))
                        (Some "Waiting on custom-provider…")
                        "long upstream delay"

                    let emptyDelta =
                        state |> note (Notification.Delta("s", None, false, "")) |> clock 13000L

                    Expect.equal (waiting emptyDelta) (Some "Waiting on custom-provider…") "an empty delta is not text"

                    let streamed =
                        state |> note (Notification.Delta("s", None, false, "partial")) |> clock 14000L

                    Expect.isNone (waiting streamed) "assistant text replaces the waiting row"

                testCase "context gauge thresholds and fixed telemetry width are stable"
                <| fun () ->
                    let horizon ratio =
                        ready ()
                        |> note (
                            Notification.Session
                                { session with
                                    context =
                                        { session.context with
                                            estimated_tokens = Some ratio } }
                        )
                        |> ClientChrome.horizonSpans palette 100 0

                    for tokens, color in [ 84000L, palette.Accent; 85000L, palette.Attention; 95000L, palette.Error ] do
                        let spans = horizon tokens

                        Expect.equal
                            (spans |> List.find (fun span -> span.Text.Contains "▰")).Style.Foreground
                            color
                            "gauge pressure threshold"

                        Expect.equal (spansText spans |> TextWidth.measure) 100 "full-width optical instrument"

                    let percent n =
                        horizon n
                        |> List.find (fun span -> span.Text.Trim().EndsWith('%'))
                        |> _.Text
                        |> TextWidth.measure

                    Expect.equal (percent 9000L) (percent 99000L) "percentage fields do not move"

                    Expect.stringContains
                        (horizon 18000L |> spansText)
                        "   12k tok"
                        "token telemetry uses a fixed field"

                testCase "datum changes typing and running hints and embeds notices"
                <| fun () ->
                    let datum width state =
                        ClientBottomPane.datumSpans palette width state |> spansText

                    Expect.stringContains
                        (datum 100 (ready () |> typeText "hello"))
                        "Enter send · Shift+Enter newline"
                        "typing hints"

                    Expect.stringContains (datum 100 (running ())) "Enter queue · Esc interrupt" "type-ahead hints"

                    let initial = ready ()

                    let saved =
                        { initial with
                            feedback = ClientFeedback.confirm "Saved" initial.feedback }

                    Expect.stringContains (datum 100 saved) "✓ Saved" "success illuminates the existing rule"

                    Expect.stringContains
                        (datum 100 (ready () |> act (ClientAction.Notice "Error")))
                        "! Error"
                        "failure illuminates the same rule"

                    let narrow = datum 40 (ready () |> typeText "hello")
                    Expect.stringContains narrow "Enter send" "primary hint survives"
                    Expect.isFalse (narrow.Contains "Shift+Enter") "whole low-priority token is dropped"
                    Expect.equal (TextWidth.measure narrow) 40 "no overrun"

                testCase "shortcuts reserve responsive rows below the datum and preserve reading"
                <| fun () ->
                    for width, height, rows in
                        [ 100, 24, 12; 79, 24, 12; 52, 24, 12; 51, 24, 12; 40, 12, 4; 160, 12, 4 ] do
                        let state = ready () |> act (ClientAction.OpenPanel PanelKind.Help)
                        let layout = ClientComposer.layout width height state
                        let _, tree = render width height false state

                        let tray =
                            bounds (PanelControlKey.display PanelKind.Help (Some ReaderSlot.Help)) tree

                        let datum = bounds "footer.supporting" tree
                        Expect.equal tray.Height rows "responsive rows"
                        Expect.equal tray.Y (datum.Y + 1) "directly below the dock"
                        Expect.isGreaterThanOrEqual layout.workRows 4 "four reading rows survive"

                        Expect.isFalse
                            (TerminalLayout.hasDrawer (Some PanelKind.Help))
                            "help does not replace the composer"

                testCase "editing or Escape dismisses the inline shortcut tray"
                <| fun () ->
                    let opened = ready () |> act (ClientAction.OpenPanel PanelKind.Help)
                    let typed = opened |> act (ClientAction.TypeComposerText "x")
                    Expect.isNone typed.panel "typing closes the tray"
                    Expect.equal (ClientState.composerEditor typed).Text "x" "first editing key is preserved"
                    Expect.isNone (opened |> act ClientAction.Escape).panel "Escape dismisses without sending"

                testCase "dismissing shortcuts over Settings preserves the covered sheet and composer"
                <| fun () ->
                    let settings =
                        ready ()
                        |> typeText "saved draft"
                        |> act (ClientAction.OpenPanel PanelKind.Settings)

                    let opened =
                        settings
                        |> act ClientAction.ToggleOmniPalette
                        |> act (ClientAction.SetOmniEditor(TextEditor "help"))
                        |> act (ClientAction.AcceptOmni(Some(ClientAction.OpenPanel PanelKind.Help)))

                    Expect.equal (opened.panel |> Option.map _.name) (Some PanelKind.Help) "commands open shortcuts"
                    Expect.isNonEmpty opened.coveredPanels "Settings remains covered"

                    for action in
                        [ ClientAction.TypeComposerText "x"
                          ClientAction.InsertComposerBatch "batch"
                          ClientAction.PasteComposerText "pasted\ntext"
                          ClientAction.ComposerBackspace
                          ClientAction.ComposerDelete
                          ClientAction.ComposerVertical(1, 40) ] do
                        let restored = act action opened
                        Expect.equal (restored.panel |> Option.map _.name) (Some PanelKind.Settings) "Settings returns"

                        Expect.equal
                            restored.focusOrigin.region
                            settings.focusOrigin.region
                            "focus returns to the sheet"

                        Expect.equal
                            (ClientState.composerEditor restored).Text
                            "saved draft"
                            "hidden draft is untouched"

                testCase "shortcuts and four attachments share the short terminal budget"
                <| fun () ->
                    let state =
                        ready ()
                        |> ClientConversations.change "s" (fun view ->
                            { view with
                                attachments =
                                    [ for n in 1..4 ->
                                          { id = string n
                                            path = sprintf "/project/%d.png" n
                                            label = sprintf "%d.png" n } ] })
                        |> act (ClientAction.OpenPanel PanelKind.Help)

                    let layout = ClientComposer.layout 40 12 state
                    let _, tree = render 40 12 false state

                    let tray =
                        bounds (PanelControlKey.display PanelKind.Help (Some ReaderSlot.Help)) tree

                    Expect.isGreaterThanOrEqual layout.workRows 4 "four reading rows survive attachments and shortcuts"
                    Expect.isGreaterThan layout.attachmentRows 0 "images stay accessible in the scrolling list"
                    Expect.isGreaterThan layout.shortcutRows 0 "shortcuts stay accessible in the scrolling tray"
                    Expect.equal tray.Height 1 "the list and close control share the last row"
                    Expect.equal (tray.Y + tray.Height) 12 "the tray fits on screen"

                testCase "datum action follows the leading rule and remains clickable"
                <| fun () ->
                    let actions = ResizeArray<ClientAction>()

                    let state =
                        ClientState.create "/project" "draft"
                        |> act (ClientAction.Notice ClientFeedback.unconfiguredModelHint)

                    let buffer, tree = renderWith actions.Add 84 24 false state
                    let datum = bounds "footer.supporting" tree

                    let details =
                        UiLayout.tryFind (fun node -> node.Element.Key = "footer.details") tree
                        |> Option.get

                    let row = buffer.RowText datum.Y
                    Expect.stringStarts row "── ! No model configured · Enter or /setup" "the rule starts symmetrically"
                    Expect.isTrue (row.TrimEnd().EndsWith " [Details] ──") "action is separated on the right"

                    match details.Element.Node with
                    | Button spec -> spec.Activate()
                    | _ -> failtest "Details must be an action button"

                    Expect.equal
                        (List.ofSeq actions)
                        [ ClientAction.OpenPanel PanelKind.Notice ]
                        "details remains actionable"

                testCase "empty draft retains the landing hero under slash and omni overlays"
                <| fun () ->
                    let initial = ClientState.create "/project" "draft"

                    for shown in
                        [ initial |> act ClientAction.ToggleOmniPalette
                          initial
                          |> act (ClientAction.SetEditor(EditorKey.Message "draft", TextEditor "/")) ] do
                        let _, tree = render 100 40 false shown

                        let rec conversation (node: Arranged) =
                            if node.Element.Key = "conversation" then
                                Some node
                            else
                                node.Children |> List.tryPick conversation

                        let node =
                            conversation tree
                            |> Option.defaultWith (fun () -> failtest "missing conversation")

                        let buffer = CellBuffer(100, 40)

                        match node.Element.Node with
                        | Canvas spec -> spec.Draw(Painter(buffer, node.Bounds, node.Bounds))
                        | _ -> failtest "expected the landing canvas"

                        let screen =
                            [ for y in 0 .. buffer.Height - 1 -> buffer.RowText y ] |> String.concat "\n"

                        Expect.stringContains
                            screen
                            "/ commands · @ files · ! shell · ? shortcuts"
                            "current landing hints survive overlays"

                        Expect.isFalse (screen.Contains "@ reference") "obsolete sigil hints are absent"

                testCase "empty landing remains above inline shortcuts with a framed datum"
                <| fun () ->
                    let state =
                        ClientState.create "/project" "draft"
                        |> act (ClientAction.Notice ClientFeedback.unconfiguredModelHint)
                        |> act (ClientAction.OpenPanel PanelKind.Help)

                    for state in [ state; state |> act ClientAction.DismissNotice ] do
                        let buffer, tree = render 84 24 false state
                        let editor = bounds ComposerControl.Editor.key tree

                        let screen =
                            [ for y in 0 .. editor.Y - 1 -> buffer.RowText y ] |> String.concat "\n"

                        Expect.stringContains screen "◇ Galatea" "the landing hero stays visible above the composer"
                        let datum = buffer.RowText (bounds "footer.supporting" tree).Y

                        if state.notice.IsSome then
                            Expect.stringContains
                                datum
                                "! No model configured · Enter or /setup"
                                "active errors keep priority"
                        else
                            Expect.stringStarts datum "── shortcuts " "tray context starts inside the rule"
                            Expect.stringContains (buffer.RowText 23) "[Esc Close]" "scoped close finishes the tray"
                            Expect.isFalse (datum.Contains "↑↓ scroll") "the datum keeps the tray framing quiet"

                testCase "avatar scrims cover both composer and shortcuts"
                <| fun () ->
                    let state = ready () |> act (ClientAction.OpenPanel PanelKind.Help)
                    let buffer, tree = render 100 24 true state
                    let editor = bounds ComposerControl.Editor.key tree

                    let tray =
                        bounds (PanelControlKey.display PanelKind.Help (Some ReaderSlot.Help)) tree

                    for row in [ editor.Y; tray.Y ] do
                        Expect.isTrue
                            (buffer.GraphicsScrims
                             |> List.exists (fun scrim -> scrim.Row <= row && row < scrim.Row + scrim.Rows))
                            "occupied text keeps the frosted backdrop"

                testCase "one line up pins immediately and streaming preserves the anchor"
                <| fun () ->
                    let body = String.concat "\n" [ for n in 1..25 -> string n ]
                    let reader = TranscriptState().SetEntries([ textEntry body ]).Layout(80, 4)
                    let locked = reader.Scroll(-1)
                    Expect.isFalse locked.Follow "one line breaks follow"
                    let grown = locked.SetEntries([ textEntry (body + "\n26\n27") ]).Layout(80, 4)
                    Expect.equal grown.Top locked.Top "append never yanks a pinned viewport"
                    Expect.equal grown.LinesBelow 3 "horizon counts unread visual lines"
                    Expect.isTrue (grown.JumpToLatest()).Follow "End reattaches"

                    let short =
                        TranscriptState().SetEntries([ textEntry "short" ]).Layout(80, 4).Scroll(-1)

                    Expect.isFalse short.Follow "even a pre-overflow upward gesture locks"
                    let state = running ()

                    let state =
                        { state with
                            interaction =
                                { state.interaction with
                                    readers = state.interaction.readers.Add(state.readerKey, grown) } }

                    Expect.stringContains
                        (ClientChrome.horizonSpans palette 100 0 state |> spansText)
                        "⠋ ↓ 3 new lines · End"
                        "background work uses the latest landmark while scrolled up"

                testCase "consecutive reads and skills fold and expand without folding mutations"
                <| fun () ->
                    let items =
                        [ tool "read-a" "read" "/src/A.fs"
                          tool "read-b" "read" "/src/B.fs"
                          tool "skill" "skill" "guide"
                          tool "edit" "edit" "/src/C.fs"
                          tool "shell" "shell" "dotnet test" ]

                    let state =
                        items
                        |> List.fold (fun state item -> ClientConversations.add state.selected item state) (ready ())
                        |> ClientPresentationFixture.initialize 100 24

                    let reader = state.interaction.reader state.readerKey
                    Expect.equal reader.Entries.Length 3 "one exploration branch plus two side-effect calls"
                    let group = reader.Entries.Head
                    Expect.stringContains group.label "read 2 files" "read count is semantic"
                    Expect.stringContains group.label "load 1 skill" "skills stay represented"
                    Expect.isFalse group.expanded "branch starts folded"
                    let expanded = state |> act (ClientAction.ToggleDetails group.id)

                    Expect.isTrue
                        (expanded.interaction.reader expanded.readerKey).Entries.Head.expanded
                        "disclosure opens the group"

                    Expect.stringContains
                        (expanded.interaction.reader expanded.readerKey).Entries.Head.text
                        "B.fs"
                        "every call remains inspectable in the branch"

                    Expect.equal
                        (reader.Entries |> List.tail |> List.map _.id)
                        [ "edit"; "shell" ]
                        "mutations remain individually visible"

                testCase "folded read groups expose combined readable content in Item inspection"
                <| fun () ->
                    let state =
                        ready ()
                        |> ClientConversations.add
                            "s"
                            { tool "read-a" "read" "/src/A.fs" with
                                textContent = ClientText.ofString "first file" }
                        |> ClientConversations.add
                            "s"
                            { tool "read-b" "read" "/src/B.fs" with
                                textContent = ClientText.ofString "second file" }
                        |> ClientPresentationFixture.initialize 100 24

                    let group = (state.interaction.reader state.readerKey).Entries.Head
                    let inspected = state |> act (ClientAction.InspectConversationItem group.id)
                    let inspection = inspected.panel.Value.inspection
                    Expect.equal inspected.panel.Value.name PanelKind.Item "opens Item inspection"
                    Expect.isFalse inspection.fromSelection "inspects the full group"

                    for content in [ "A.fs"; "first file"; "B.fs"; "second file" ] do
                        Expect.stringContains inspection.text content "both calls remain readable"

                testCase "an adjacent read preserves active selection on an existing read header"
                <| fun () ->
                    let state =
                        ready ()
                        |> ClientConversations.add "s" (tool "read-a" "read" "/src/A.fs")
                        |> ClientPresentationFixture.initialize 100 24

                    let reader = (state.interaction.reader state.readerKey).Layout(98, 20)
                    let entry = reader.Entries.Head

                    let selected =
                        reader
                            .BeginSelectionAt(TranscriptPosition.Summary { entryId = entry.id; offset = 0 })
                            .ExtendSelectionAt(
                                TranscriptPosition.Summary
                                    { entryId = entry.id
                                      offset = entry.label.Length }
                            )

                    Expect.isNonEmpty selected.SelectedText "the first read header owns an active selection"

                    let state = state |> act (ClientAction.SetReader(state.readerKey, selected))

                    let updated =
                        state
                        |> ClientConversations.add "s" (tool "read-b" "read" "/src/B.fs")
                        |> ClientPresentationFixture.refresh state 100 24

                    let reader = updated.interaction.reader updated.readerKey
                    Expect.equal reader.SelectedText selected.SelectedText "selected header text survives"
                    Expect.equal reader.Selection selected.Selection "selection endpoints keep their identities"
                    Expect.equal (reader.Entries |> List.map _.id) [ "read-a"; "read-b" ] "selected call stays unfolded"

                testCase "End and the horizon landmark both dispatch reattachment"
                <| fun () ->
                    let state = running ()

                    let reader =
                        TranscriptState()
                            .SetEntries([ textEntry (String.replicate 40 "line\n") ])
                            .Layout(98, 10)
                            .Scroll(-1)

                    let state =
                        { state with
                            interaction =
                                { state.interaction with
                                    readers = state.interaction.readers.Add(state.readerKey, reader) } }

                    let actions = ResizeArray<ClientAction>()
                    let _, tree = renderWith actions.Add 100 24 false state

                    let editor =
                        UiLayout.tryFind (fun node -> node.Element.Key = ComposerControl.Editor.key) tree
                        |> Option.get

                    (configured editor).TryFind(KeyPress.Of Key.End)
                    |> Option.get
                    |> fun press -> press ()

                    Expect.equal
                        (List.ofSeq actions)
                        [ ClientAction.JumpToLatest ]
                        "End on the composer reattaches without editing"

                    actions.Clear()

                    let rule =
                        UiLayout.tryFind (fun node -> node.Element.Key = "horizon.latest") tree
                        |> Option.get

                    let click = (configured rule).Click |> Option.get

                    click
                        { Column = rule.Bounds.X
                          Row = rule.Bounds.Y
                          LocalColumn = 0
                          LocalRow = 0
                          Bounds = rule.Bounds
                          Button = MouseButton.Left
                          Modifiers = Modifiers.None
                          ClickCount = 1 }

                    Expect.equal
                        (List.ofSeq actions)
                        [ ClientAction.JumpToLatest ]
                        "landmark click uses the same pure action"

                testCase "retry admission remains pinned ahead of ordinary omni actions"
                <| fun () ->
                    let state =
                        ready ()
                        |> typeText "hello"
                        |> act ClientAction.ComposerEnter
                        |> apply (ClientEvent.Disconnected "lost")

                    let state = { state with connected = true } |> act ClientAction.OpenOmniPalette

                    let matches =
                        CommandSuggestions.omni state.interaction.omniPalette.Value state
                        |> CommandCompletion.matches

                    Expect.isTrue
                        (match matches.Head.action with
                         | ClientAction.RetryPending _ -> true
                         | _ -> false)
                        "unknown admission recovery precedes A-Z commands"

                testCase "mutation headers expose tabular added and removed line counts"
                <| fun () ->
                    let item =
                        tool "edit" "edit" "a.fs"
                        |> ClientItem.diff (
                            Some
                                { text = "--- a\n+++ b\n-old\n+new\n+next\n"
                                  complete = true }
                        )

                    let state =
                        ready ()
                        |> ClientConversations.add "s" item
                        |> ClientPresentationFixture.initialize 100 24

                    Expect.stringContains
                        (state.interaction.reader state.readerKey).Entries.Head.label
                        "+   2 −   1"
                        "counts exclude patch metadata"

                testCase "selection and code-block copying strip gutters and diff prefixes only in code"
                <| fun () ->
                    for language, body, expected in
                        [ "fs", "  12 │ let x = 1\n  13 │ -value", "let x = 1\n-value"
                          "fs", "    12\tlet x = 1\n    13\t-value", "let x = 1\n-value"
                          "fs", "42 | flags", "42 | flags"
                          "diff", "+added\n-removed\n context", "added\nremoved\ncontext" ] do
                        let source = "```" + language + "\n" + body + "\n```"
                        let start = source.IndexOf('\n') + 1

                        let reader =
                            TranscriptState()
                                .SetEntries(
                                    [ { textEntry source with
                                          state = ItemState.Complete
                                          complete = true } ]
                                )
                                .Layout(80, 20)

                        let selected =
                            reader
                                .BeginSelection({ entryId = "body"; offset = start })
                                .ExtendSelection(
                                    { entryId = "body"
                                      offset = start + body.Length }
                                )

                        Expect.equal
                            selected.SelectedText
                            expected
                            "source-aware selection excludes only presentation prefixes"

                        Expect.equal selected.CodeBlockAtCursor (Some expected) "copy-code uses the same clean contract"

                        let header =
                            reader.VisibleRows |> Array.findIndex (fun row -> row.style = CodeHeader)

                        Expect.equal
                            (reader.CopyCodeAtHeader header)
                            (Some expected)
                            "the header copies the exact block"

                testCase "unfocused notifications require five seconds unless input is needed"
                <| fun () ->
                    let notify snapshot state =
                        ClientTransition.update 0L (ClientEvent.Received(Notification.Session snapshot)) state
                        |> snd
                        |> List.exists (function
                            | ClientEffect.NotifyAttention _ -> true
                            | _ -> false)

                    for focused in [ true; false ] do
                        for elapsed in [ 4999L; 5000L ] do
                            let state =
                                running ()
                                |> clock (1000L + elapsed)
                                |> apply (ClientEvent.TerminalFocusChanged focused)

                            Expect.equal
                                (notify session state)
                                (not focused && elapsed >= 5000L)
                                "completion gate is conjunctive"

                            let question =
                                { id = "approval"
                                  kind = QuestionKind.Approval
                                  text = "Allow?"
                                  options = [] }

                            Expect.equal
                                (notify
                                    { session with
                                        state = SessionRunState.Waiting
                                        question = Some question }
                                    state)
                                (not focused)
                                "approval bypasses duration but never focus"

                testCase "type-ahead stays editable and interruption preserves partial output with duration"
                <| fun () ->
                    let state =
                        running ()
                        |> note (Notification.Delta("s", None, false, "partial response"))
                        |> typeText "next request"
                        |> clock 4500L

                    Expect.equal (ClientState.composerEditor state).Text "next request" "streaming never locks input"

                    let stopped =
                        state |> act ClientAction.Escape |> note (Notification.Session session)

                    let partial =
                        (ClientState.conversation stopped).items
                        |> Map.values
                        |> Seq.find (fun item -> item.text.Contains "partial response")

                    Expect.equal partial.state ItemState.Interrupted "partial response remains honest"
                    Expect.stringContains partial.label "✕ interrupted after 3s" "duration survives settlement"

                    let buffer, _ = render 84 24 false stopped
                    let screen = [ for y in 0..23 -> buffer.RowText y ] |> String.concat "\n"
                    Expect.stringContains screen "partial response" "partial assistant output remains visible"
                    Expect.stringContains screen "✕ interrupted after 3s" "interrupted duration renders with the reply"

                    Expect.equal
                        (ClientState.composerEditor stopped).Text
                        "next request"
                        "interruption preserves type-ahead" ] ]
