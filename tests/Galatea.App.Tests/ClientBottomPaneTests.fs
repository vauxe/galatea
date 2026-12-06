module Galatea.App.ClientBottomPaneTests

open System.IO
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private draft text =
    let state = ClientState.create "/project" "main"

    { state with
        connection = ConnectionState.Connected
        interaction =
            { state.interaction with
                editors = Map.ofList [ (EditorKey.Message "main"), TextEditor text ]
            }
    }

let private focus region (state: ClientSnapshot) =
    { state with
        interaction =
            { state.interaction with
                terminal =
                    { state.interaction.terminal with
                        FocusedKey =
                            if region = FocusRegion.Composer.key then
                                ComposerControl.Editor.key
                            else
                                region
                        FocusedRegion = region
                    }
            }
    }

let private footer columns state = BottomChrome.supporting columns state

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "composer rules stay distinct and progress has no completion mark"
                <| fun _ ->
                    let initial = draft ""

                    for palette in
                        [
                            TerminalTheme.createForBackground None
                            TerminalTheme.createForBackground (Some(15uy, 19uy, 27uy))
                            TerminalTheme.createForBackground (Some(240uy, 244uy, 249uy))
                            TerminalTheme.avatarPalette
                        ] do
                        Expect.notEqual
                            palette.ComposerBorder
                            palette.Hairline
                            "entry borders have a dedicated brighter color"

                        let horizon = BottomChrome.horizonSpans palette 80 0 initial
                        let footer = BottomChrome.datumSpans palette 80 initial

                        for spans in [ horizon; footer ] do
                            Expect.exists
                                spans
                                (fun span ->
                                    span.NoSelect
                                    && span.Text.Contains "─"
                                    && span.Style.Foreground = palette.ComposerBorder)
                                "each border uses the composer color"

                    let loading =
                        { initial with
                            feedback = ClientFeedback.progress "Loading text to copy…" initial.feedback
                        }

                    Expect.equal
                        (footer 80 loading).noticeTone
                        FooterTone.Progress
                        "in-progress feedback has no check mark"

                    let copied =
                        { initial with
                            feedback = ClientFeedback.confirm "Copied." loading.feedback
                        }

                    Expect.equal
                        (footer 80 copied).noticeTone
                        FooterTone.Confirmation
                        "finished copy is marked as success"
                testCase "full terminal retains composer geometry and required controls"
                <| fun _ ->
                    for draftRows in 1..6 do
                        let full = TerminalLayout.calculate 45 draftRows
                        let rows = 18
                        let shared = TerminalLayout.calculate rows draftRows
                        Expect.equal shared.composerRows draftRows "all input rows remain visible"
                        Expect.equal shared.composerGapRows full.composerGapRows "horizon row"
                        Expect.equal shared.supportingRows full.supportingRows "supporting controls"
                        Expect.isGreaterThanOrEqual shared.workRows 4 "readable conversation"
                testCase "image-only draft retains the supporting Send row in a short terminal"
                <| fun () ->
                    let initial = draft ""

                    let attached =
                        ClientConversations.change
                            initial.selected
                            (fun view ->
                                { view with
                                    attachments =
                                        [
                                            {
                                                id = "image"
                                                path = "/project/image.png"
                                                label = "image.png"
                                            }
                                        ]
                                })
                            initial

                    let layout = Composer.layout 60 8 attached
                    Expect.equal layout.attachmentRows 1 "the image occupies one row"
                    Expect.equal layout.supportingRows 1 "the image-only draft still gets a footer"
                    Expect.stringContains (footer 60 attached).hints "send" "the footer offers Send"

                testCase "idle datum separates context from responsive shortcut hints"
                <| fun () ->
                    let empty = draft ""
                    let wide = footer 80 empty
                    Expect.equal wide.context "auto · project" "quiet context lives on the left"
                    Expect.stringContains wide.hints "Shift+Tab mode · ? keys" "idle key hints live on the right"
                    let narrow = footer 40 empty
                    Expect.stringContains narrow.hints "/ commands" "compact discoverability"
                    Expect.isLessThanOrEqual (TextWidth.measure narrow.hints) 20 "whole hint tokens fit"
                testCase "avatar overlay hints stay optional and typing prioritizes send"
                <| fun () ->
                    let state = draft ""

                    let avatar = AvatarInteraction.initial

                    let active =
                        { state with
                            interaction =
                                { state.interaction with
                                    avatar = Some avatar
                                }
                        }

                    Expect.stringContains
                        (footer 100 active).hints
                        "Alt+V Hide UI"
                        "wide idle windows retain the optional shortcut"

                    Expect.isFalse ((footer 20 active).hints.Contains "Alt+V") "compact windows drop secondary keys"
                    Expect.isFalse ((footer 100 state).hints.Contains "Alt+V") "disabled avatar has no overlay hint"
                    Expect.stringStarts (footer 80 (draft "hello")).hints "Enter send" "typing prioritizes send"
                testCase "compact drafts retain the Send hint"
                <| fun _ ->
                    Expect.equal
                        (Composer.layout 40 8 (draft "text")).supportingRows
                        1
                        "compact drafts retain the Send hint"
                testCase "draft hints follow the send binding and focused surface"
                <| fun _ ->
                    let state = draft "Explain this code"
                    Expect.stringStarts (footer 80 state).hints "Enter send" "typing has an explicit next action"
                    let reading = footer 80 (focus "conversation" state)
                    Expect.isFalse (reading.hints.Contains "send") "reading does not advertise a composer key"
                    Expect.stringContains reading.hints "Esc Back" "reading exposes its return key"
                testCase "work-area panels leave composer hints attached to the input owner"
                <| fun _ ->
                    let opened, _ =
                        ClientTransition.update 0L (ClientEvent.Act(ClientAction.OpenShortcuts)) (draft "Question")

                    let editing = focus "composer" opened

                    Expect.equal (footer 80 editing).hints "" "the inline tray renders its own close control"

                    Expect.isFalse ((footer 80 opened).hints.Contains "send") "panel focus has its own actions"
                testCase "offline drafts expose recovery and retain exact text"
                <| fun _ ->
                    let state =
                        { draft "中文 draft" with
                            connection = ConnectionState.Disconnected
                        }

                    let shown = footer 40 state
                    Expect.equal shown.action (Some FooterAction.Reconnect) "recovery stays actionable"
                    Expect.equal shown.context "Offline" "the footer reports the connection state"
                    Expect.equal (ClientState.composerEditor state).Text "中文 draft" "presentation is read-only"

                    let focused =
                        { state with
                            interaction =
                                { state.interaction with
                                    terminal =
                                        { state.interaction.terminal with
                                            FocusedKey = "footer.reconnect"
                                            FocusedRegion = ""
                                        }
                                }
                        }

                    Expect.equal (footer 40 focused) shown "recovery remains available while its button has focus"
                testCase "empty composer hints omit redundant Left Sessions shortcut"
                <| fun _ ->
                    let state = draft ""

                    let text = (footer 80 state).hints
                    Expect.isFalse (text.Contains("Left Sessions")) "hints omit Left Sessions"
                    Expect.isFalse (text.Contains("← Sessions")) "hints omit ← Sessions"
                testCase "complete hints fit narrow windows without partial key labels"
                <| fun _ ->
                    for width in [ 20; 28; 40; 60; 80 ] do
                        let shown = footer width (draft "text")
                        Expect.stringStarts shown.hints "Enter send" "the primary action fits the minimum window"
                        Expect.isLessThanOrEqual (TextWidth.measure shown.hints) (width - 2) "hints respect cell width"
                testCase "composer wrapping uses its actual two-cell prompt width"
                <| fun _ ->
                    let state = draft (String.replicate 31 "x")

                    Expect.equal
                        (Composer.layout 40 24 state).composerRows
                        1
                        "31 cells and the cursor fit beside Send and the prompt"

                    let wider = draft (String.replicate 32 "x")

                    Expect.equal
                        (Composer.layout 40 24 wider).composerRows
                        2
                        "the cursor wraps after the last text cell"

                    Expect.equal
                        (Composer.layout 40 10 (focus "conversation" wider))
                        (Composer.layout 40 10 wider)
                        "focus-only changes keep the footer geometry"
                testCase "compact layouts preserve controls and reclaim decoration first"
                <| fun _ ->
                    let crowded = TerminalLayout.calculate 12 6

                    Expect.isGreaterThanOrEqual crowded.workRows 4 "reading remains usable with shell and jump"

                    Expect.equal crowded.composerGapRows 1 "the horizon fits beside shell and jump rows"

                    for rows in [ 6..40 ] do
                        let layout = TerminalLayout.calculate rows 6

                        if rows >= layout.minimumRows then
                            let allocated =
                                layout.workRows
                                + layout.composerRows
                                + layout.composerGapRows
                                + layout.supportingRows

                            Expect.equal allocated rows "usable layouts never clip required controls"
                            Expect.isGreaterThanOrEqual layout.workRows 1 "at least one work row remains"
                            Expect.isGreaterThanOrEqual layout.composerRows 1 "input remains editable"
            ]
    ]


module private Presentation =

    open System
    open System.Collections.Generic
    open System.IO
    open Expecto
    open Galatea.App
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui

    open Galatea.App.ClientViewTestFixture

    let tests =
        testList
            "bottom pane presentation/unit"
            [
                testCase "datum changes typing and running hints and embeds notices"
                <| fun () ->
                    let datum width state =
                        BottomChrome.datumSpans palette width state |> spansText

                    Expect.stringContains
                        (datum 100 (ready () |> typeText "hello"))
                        "Enter send · Shift+Enter newline"
                        "typing hints"

                    Expect.stringContains (datum 100 (running ())) "Enter queue · Esc interrupt" "type-ahead hints"

                    let initial = ready ()

                    let saved =
                        { initial with
                            feedback = ClientFeedback.confirm "Saved" initial.feedback
                        }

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
                        let state = ready () |> act (ClientAction.OpenShortcuts)
                        let layout = Composer.layout width height state
                        let _, tree = render width height false state

                        let tray = bounds (ComposerTray.shortcutsKey) tree

                        let datum = bounds "footer.supporting" tree
                        Expect.equal tray.Height rows "responsive rows"
                        Expect.equal tray.Y (datum.Y + 1) "directly below the dock"
                        Expect.isGreaterThanOrEqual layout.workRows 4 "four reading rows survive"

                        Expect.isFalse (TerminalLayout.hasDrawer state.panel) "help does not replace the composer"
                testCase "editing or Escape dismisses the inline shortcut tray"
                <| fun () ->
                    let opened = ready () |> act (ClientAction.OpenShortcuts)
                    let typed = opened |> act (ClientAction.TypeComposerText "x")
                    Expect.isNone typed.panel "typing leaves the panel stack empty"
                    Expect.isNone typed.interaction.shortcuts "typing closes the tray"
                    Expect.equal (ClientState.composerEditor typed).Text "x" "first editing key is preserved"

                    Expect.isNone
                        (opened |> act ClientAction.Escape).interaction.shortcuts
                        "Escape dismisses without sending"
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
                        |> act (ClientAction.AcceptOmni(Some(ClientAction.OpenShortcuts)))

                    Expect.equal opened.interaction.shortcuts (Some 0) "commands open shortcuts"
                    Expect.equal opened.panel settings.panel "Settings retains its original instance"
                    Expect.equal opened.coveredPanels settings.coveredPanels "shortcuts do not alter the panel stack"

                    for action in
                        [
                            ClientAction.TypeComposerText "x"
                            ClientAction.InsertComposerBatch "batch"
                            ClientAction.PasteComposerText "pasted\ntext"
                            ClientAction.ComposerBackspace
                            ClientAction.ComposerDelete
                            ClientAction.ComposerVertical(1, 40)
                        ] do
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
                                    [
                                        for n in 1..4 ->
                                            {
                                                id = string n
                                                path = sprintf "/project/%d.png" n
                                                label = sprintf "%d.png" n
                                            }
                                    ]
                            })
                        |> act (ClientAction.OpenShortcuts)

                    let layout = Composer.layout 40 12 state
                    let _, tree = render 40 12 false state

                    let tray = bounds (ComposerTray.shortcutsKey) tree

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

                    Expect.stringStarts
                        row
                        "── auto · ! No model configured · Enter or /setup"
                        "the rule starts symmetrically"

                    Expect.isTrue (row.TrimEnd().EndsWith " [Details] ──") "action is separated on the right"

                    match details.Element.Node with
                    | Button spec -> spec.Activate()
                    | _ -> failtest "Details must be an action button"

                    Expect.equal
                        (List.ofSeq actions)
                        [ ClientAction.OpenPanel PanelKind.Notice ]
                        "details remains actionable"
                testCase "empty landing remains above inline shortcuts with a framed datum"
                <| fun () ->
                    let state =
                        ClientState.create "/project" "draft"
                        |> act (ClientAction.Notice ClientFeedback.unconfiguredModelHint)
                        |> act (ClientAction.OpenShortcuts)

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
                            Expect.stringStarts datum "── auto · shortcuts " "tray context starts inside the rule"
                            Expect.stringContains (buffer.RowText 23) "[Esc Close]" "scoped close finishes the tray"
                            Expect.isFalse (datum.Contains "↑↓ scroll") "the datum keeps the tray framing quiet"
                testCase "avatar scrims cover both composer and shortcuts"
                <| fun () ->
                    let state = ready () |> act (ClientAction.OpenShortcuts)
                    let buffer, tree = render 100 24 true state
                    let editor = bounds ComposerControl.Editor.key tree

                    let tray = bounds (ComposerTray.shortcutsKey) tree

                    for row in [ editor.Y; tray.Y ] do
                        Expect.isTrue
                            (buffer.GraphicsScrims
                             |> List.exists (fun scrim -> scrim.Row <= row && row < scrim.Row + scrim.Rows))
                            "occupied text keeps the frosted backdrop"
            ]


let private todoTests =
    let item title status : TodoItemSnapshot = { title = title; status = status }
    let doneItem = item "Finished" TodoStatus.Done

    let stateWith items =
        ClientViewTestFixture.ready ()
        |> ClientViewTestFixture.note (
            ServerFrame.Event(
                HostEvent.Session
                    { ClientViewTestFixture.session with
                        todos = Some items
                    }
            )
        )

    let visible tree =
        UiLayout.tryFind (fun node -> node.Element.Key = ComposerControl.Todo.key) tree

    testList
        "todo/unit"
        [
            testCase "empty and collapsed checklists use zero or one row with the correct summary"
            <| fun () ->
                let cases =
                    [
                        [ doneItem; item "Implement storage" TodoStatus.InProgress ], "▸ 1/2 · Implement storage"
                        [
                            doneItem
                            item "Implement storage" TodoStatus.InProgress
                            item "Build" TodoStatus.InProgress
                        ],
                        "▸ 1/3 · 2 active · Implement storage"
                        [ doneItem; item "Write integration tests" TodoStatus.Pending ],
                        "○ 1/2 · Write integration tests"
                        [ doneItem; doneItem ], "✓ 2/2 done"
                        [
                            doneItem
                            item "Blocked" TodoStatus.Failed
                            item "Optional" TodoStatus.Skipped
                        ],
                        "✗ 1/3 · 1 failed · 1 skipped"
                        [ doneItem; item "Optional" TodoStatus.Skipped ], "– 1/2 · 1 skipped"
                        [ item "Blocked" TodoStatus.Failed ], "✗ 0/1 · 1 failed"
                    ]

                let empty = stateWith []
                let emptyLayout = Composer.layout 80 24 empty
                Expect.equal emptyLayout.todoRows 0 "that's zero rows for a clear"
                let _, tree = ClientViewTestFixture.render 80 24 false empty
                Expect.isNone (visible tree) "there is no empty control"

                for items, expected in cases do
                    let state = stateWith items
                    let layout = Composer.layout 80 24 state
                    let buffer, tree = ClientViewTestFixture.render 80 24 false state
                    let row = (visible tree).Value.Bounds
                    let horizon = ClientViewTestFixture.bounds "composer:horizon" tree
                    Expect.equal layout.todoRows 1 "one collapsed row"
                    Expect.equal row.Height 1 "one-row button"
                    Expect.equal (row.Y + 1) horizon.Y "immediately above horizon"
                    Expect.equal (buffer.RowText(row.Y).TrimEnd()) expected "status summary"

            testCase "expanded CJK titles are clipped and the transcript keeps four rows"
            <| fun () ->
                let items =
                    [
                        for index in 1..12 -> item (string<int> index + String.replicate 20 "中文") TodoStatus.InProgress
                    ]

                let state =
                    stateWith items |> ClientViewTestFixture.act (ClientAction.ToggleTodo "s")

                let layout = Composer.layout 20 24 state
                let buffer, tree = ClientViewTestFixture.render 20 24 false state
                let row = (visible tree).Value.Bounds
                let list = ClientViewTestFixture.bounds "composer:todo-items:s" tree
                Expect.equal layout.todoRows 8 "expanded strip has seven visible items"
                Expect.equal list.Height 7 "scrolling has seven visible rows"
                Expect.stringStarts (buffer.RowText row.Y) "▸ 0/12 · 12 active" "counts take precedence"
                let itemLine = buffer.RowText(list.Y).TrimEnd()
                Expect.stringContains itemLine "…" "title truncates at display width"
                Expect.isLessThanOrEqual (TextWidth.measure itemLine) 20 "wide characters fit in the viewport"

                for rows in 5..14 do
                    let layout = Composer.layout 40 rows state

                    Expect.equal
                        layout.todoRows
                        (min 8 (max 0 (rows - layout.composerRows - layout.composerGapRows - layout.supportingRows - 4)))
                        "expanded rows shrink before reading space"

                    if layout.todoRows > 0 then
                        Expect.isGreaterThanOrEqual layout.workRows 4 "four work rows"

            testCase "todo hides under trays, docked gates, panels and Group main views"
            <| fun () ->
                let state = stateWith [ item "Track progress" TodoStatus.Pending ]
                let active = ClientViewTestFixture.act
                let focused = focus FocusRegion.Composer.key state

                for name, covered in
                    [
                        "inline slash tray", ClientViewTestFixture.typeText "/" focused
                        "shortcut tray", active (ClientAction.OpenShortcuts) state
                        "docked gate", active (ClientAction.OpenPanel PanelKind.Rename) state
                        "bottom sheet", active (ClientAction.OpenPanel PanelKind.Status) state
                        "omni palette", active ClientAction.ToggleOmniPalette state
                        "Group",
                        { state with
                            active = ActiveSurface.Group "group"
                        }
                        "shell", active (ClientAction.SetShellMode true) state
                    ] do
                    Expect.equal (Composer.layout 80 24 covered).todoRows 0 name
                    let _, tree = ClientViewTestFixture.render 80 24 false covered
                    Expect.isNone (visible tree) name
        ]

let tests =
    testList "client bottom pane" (existingTests @ [ Presentation.tests; todoTests ])
