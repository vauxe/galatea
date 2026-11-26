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
              [ testCase "full terminal retains composer geometry and required controls"
                <| fun _ ->
                    for draftRows in 1..6 do
                        for shell in [ false; true ] do
                            for jump in [ false; true ] do
                                let full = TerminalLayout.calculate 45 draftRows true shell jump
                                let rows = 18
                                let shared = TerminalLayout.calculate rows draftRows true shell jump
                                Expect.equal shared.composerRows draftRows "all input rows remain visible"
                                Expect.equal shared.composerGapRows full.composerGapRows "horizon row"
                                Expect.equal shared.bottomPaddingRows full.bottomPaddingRows "bottom margin"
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
                    Expect.stringContains (footer 60 attached).text "Send" "the footer offers Send"

                testCase "idle footer advertises commands and shortcuts"
                <| fun _ ->
                    let empty = draft ""
                    let wide = footer 80 empty
                    Expect.stringContains wide.text "/ commands · ? shortcuts" "both menus are discoverable"

                    let narrow = footer 40 empty
                    Expect.stringContains narrow.text "/ commands" "40-column idle footer retains / commands"

                    Expect.isLessThanOrEqual
                        (TextWidth.measure narrow.text)
                        38
                        "narrow hint fits available footer width"
                testCase "the idle composer advertises Alt+V only when the avatar is active and the hint fits"
                <| fun _ ->
                    let active (state: ClientSnapshot) =
                        let avatar =
                            Path.Combine(Path.GetTempPath(), "avatar.pmx")
                            |> AvatarSettingFields.defaultsForModel
                            |> AvatarInteraction.create

                        { state with
                            interaction =
                                { state.interaction with
                                    avatar = Some avatar } }

                    let empty = draft ""

                    Expect.stringContains
                        (footer 80 (active empty)).text
                        "auto · project · / commands · ? shortcuts · Alt+V Hide UI"
                        "hint follows commands"

                    Expect.isFalse
                        ((footer 20 (active empty)).text.Contains "Alt+V")
                        "narrow footer drops the complete hint"

                    Expect.isFalse ((footer 80 empty).text.Contains "Alt+V") "disabled avatar has no overlay shortcut"

                    Expect.stringStarts
                        (footer 80 (active (draft "hello"))).text
                        "Enter Send"
                        "typing shows the send action"
                testCase "compact drafts retain the Send hint"
                <| fun _ ->
                    Expect.equal
                        (ClientComposer.layout 40 8 (draft "text")).supportingRows
                        1
                        "compact drafts retain the Send hint"
                testCase "draft hints follow the send binding and focused surface"
                <| fun _ ->
                    let state = draft "Explain this code"
                    Expect.stringStarts (footer 80 state).text "Enter Send" "typing has an explicit next action"
                    let reading = footer 80 (focus "conversation" state)
                    Expect.isFalse (reading.text.Contains "Send") "reading does not advertise a composer key"
                    Expect.stringContains reading.text "Esc Back" "reading exposes its return key"
                testCase "work-area panels leave composer hints attached to the input owner"
                <| fun _ ->
                    let opened, _ =
                        ClientTransition.update
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Help))
                            (draft "Question")

                    let editing = focus "composer" opened

                    Expect.equal
                        (footer 80 editing).text
                        "Enter Send"
                        "an open work area does not turn send into choose"

                    Expect.isFalse ((footer 80 opened).text.Contains "Send") "panel focus has its own actions"
                testCase "offline drafts expose recovery and retain exact text"
                <| fun _ ->
                    let state =
                        { draft "中文 draft" with
                            connected = false }

                    let shown = footer 40 state
                    Expect.equal shown.action (Some FooterAction.Reconnect) "recovery stays actionable"
                    Expect.equal shown.text "Offline" "the footer reports the connection state"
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

                    let text = (footer 80 state).text
                    Expect.isFalse (text.Contains("Left Sessions")) "hints omit Left Sessions"
                    Expect.isFalse (text.Contains("← Sessions")) "hints omit ← Sessions"
                testCase "complete hints fit narrow windows without partial key labels"
                <| fun _ ->
                    for width in [ 20; 28; 40; 60; 80 ] do
                        let shown = footer width (draft "text")
                        Expect.stringStarts shown.text "Enter Send" "the primary action fits the minimum window"
                        Expect.isLessThanOrEqual (TextWidth.measure shown.text) (width - 2) "hints respect cell width"
                testCase "composer wrapping uses its actual two-cell prompt width"
                <| fun _ ->
                    let state = draft (String.replicate 37 "x")

                    Expect.equal
                        (ClientComposer.layout 40 24 state).composerRows
                        1
                        "37 cells and the cursor fit after the prompt"

                    let wider = draft (String.replicate 38 "x")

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
                    let crowded = TerminalLayout.calculate 12 6 true true true

                    Expect.isGreaterThanOrEqual crowded.workRows 4 "reading remains usable with shell and jump"

                    Expect.equal crowded.composerGapRows 1 "the horizon fits beside shell and jump rows"

                    for rows in [ 6..40 ] do
                        for shell, jump in [ false, false; true, true; false, true ] do
                            let layout = TerminalLayout.calculate rows 6 true shell jump

                            if rows >= layout.minimumRows then
                                let allocated =
                                    layout.workRows
                                    + layout.composerRows
                                    + layout.composerGapRows
                                    + layout.bottomPaddingRows
                                    + layout.supportingRows
                                    + layout.headerRows
                                    + (if shell then 1 else 0)
                                    + (if jump then 1 else 0)

                                Expect.equal allocated rows "usable layouts never clip required controls"
                                Expect.isGreaterThanOrEqual layout.workRows 1 "at least one work row remains"
                                Expect.isGreaterThanOrEqual layout.composerRows 1 "input remains editable" ] ]
