module Galatea.App.ClientBottomPaneTests

open System.IO
open Expecto
open Galatea.Terminal
open Galatea.Tui

let private draft text =
    let state = ClientState.create "/project" "main"

    { state with
        connected = true
        interaction =
            { state.interaction with
                editors = Map.ofList [ (EditorKey.Message "main"), TextEditor text ] } }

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
                        FocusedRegion = region } } }

let private footer columns state =
    ClientBottomPane.supporting columns state

let tests =
    testList
        "client bottom pane"
        [ testList
              "unit"
              [ testCase "composer rules stay distinct and progress has no completion mark"
                <| fun _ ->
                    let initial = draft ""

                    for palette in
                        [ TerminalTheme.createForBackground None
                          TerminalTheme.createForBackground (Some(15uy, 19uy, 27uy))
                          TerminalTheme.createForBackground (Some(240uy, 244uy, 249uy))
                          TerminalTheme.avatarPalette ] do
                        Expect.notEqual
                            palette.ComposerBorder
                            palette.Hairline
                            "entry borders have a dedicated brighter color"

                        let horizon = ClientChrome.horizonSpans palette 80 0 initial
                        let footer = ClientBottomPane.datumSpans palette 80 initial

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
                            feedback = ClientFeedback.progress "Loading text to copy…" initial.feedback }

                    Expect.equal
                        (footer 80 loading).noticeTone
                        FooterTone.Progress
                        "in-progress feedback has no check mark"

                    let copied =
                        { initial with
                            feedback = ClientFeedback.confirm "Copied." loading.feedback }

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
                                        [ { id = "image"
                                            path = "/project/image.png"
                                            label = "image.png" } ] })
                            initial

                    let layout = ClientComposer.layout 60 8 attached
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

                    let avatar =
                        Path.Combine(Path.GetTempPath(), "avatar.pmx")
                        |> AvatarSettingFields.defaultsForModel
                        |> AvatarInteraction.create

                    let active =
                        { state with
                            interaction =
                                { state.interaction with
                                    avatar = Some avatar } }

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
                        (ClientComposer.layout 40 8 (draft "text")).supportingRows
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
                        ClientTransition.update
                            0L
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Help))
                            (draft "Question")

                    let editing = focus "composer" opened

                    Expect.equal (footer 80 editing).hints "" "the inline tray renders its own close control"

                    Expect.isFalse ((footer 80 opened).hints.Contains "send") "panel focus has its own actions"
                testCase "offline drafts expose recovery and retain exact text"
                <| fun _ ->
                    let state =
                        { draft "中文 draft" with
                            connected = false }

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
                                            FocusedRegion = "" } } }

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
                        (ClientComposer.layout 40 24 state).composerRows
                        1
                        "31 cells and the cursor fit beside Send and the prompt"

                    let wider = draft (String.replicate 32 "x")

                    Expect.equal
                        (ClientComposer.layout 40 24 wider).composerRows
                        2
                        "the cursor wraps after the last text cell"

                    Expect.equal
                        (ClientComposer.layout 40 10 (focus "conversation" wider))
                        (ClientComposer.layout 40 10 wider)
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
                            Expect.isGreaterThanOrEqual layout.composerRows 1 "input remains editable" ] ]
