module Galatea.App.ClientBottomPaneTests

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
                        FocusedKey = region
                        FocusedRegion = region } } }

let private footer columns state =
    ClientBottomPane.supporting columns (CommandCompletion()) state

let tests =
    testList
        "client bottom pane"
        [ testList
              "unit"
              [ testCase "shared terminal retains normal composer geometry and required controls"
                <| fun _ ->
                    for draftRows in 1..6 do
                        for reference in [ false; true ] do
                            for shell in [ false; true ] do
                                for jump in [ false; true ] do
                                    let full = TerminalLayout.calculate 100 45 draftRows true reference shell jump
                                    let rows = TerminalLayout.minimumConversationRows 45 full
                                    let shared = TerminalLayout.calculate 100 rows draftRows true reference shell jump
                                    Expect.equal shared.composerRows draftRows "all input rows remain visible"
                                    Expect.equal shared.composerGapRows full.composerGapRows "symmetric input padding"
                                    Expect.equal shared.bottomPaddingRows full.bottomPaddingRows "bottom margin"
                                    Expect.equal shared.supportingRows full.supportingRows "supporting controls"
                                    Expect.isGreaterThanOrEqual shared.workRows 4 "readable conversation"
                testCase "completion navigation hints omit reassigned directions"
                <| fun _ ->
                    let state = draft "/"

                    let choice =
                        { command = "help"
                          name = "Help"
                          description = ""
                          disabledReason = None
                          run = ignore }

                    let completion = (CommandCompletion()).Update("/", 1, [ choice ])

                    for up, down in [ false, false; true, false; false, true; true, true ] do
                        let bindings = state.interaction.preferences.bindings

                        let bindings =
                            if up then
                                bindings.Add(KeyActionId.ApplicationHelp, [ "Up" ])
                            else
                                bindings

                        let bindings =
                            if down then
                                bindings.Add(KeyActionId.ApplicationSettings, [ "Down" ])
                            else
                                bindings

                        let rebound =
                            { state with
                                interaction =
                                    { state.interaction with
                                        preferences =
                                            { state.interaction.preferences with
                                                bindings = bindings } } }

                        let shown = ClientBottomPane.completionHint 80 completion rebound
                        Expect.equal (shown.Contains "↑") (not up) "only an available Up is advertised"
                        Expect.equal (shown.Contains "↓") (not down) "only an available Down is advertised"
                        let compact = ClientBottomPane.completionHint 24 completion rebound
                        Expect.stringContains compact "Enter run" "narrow hints preserve the primary action"
                        Expect.stringContains compact "Esc back" "narrow hints preserve dismissal"
                        Expect.isLessThanOrEqual (TextWidth.measure compact) 24 "whole hints fit the overlay"
                testCase "completion and send hints belong to the editor rather than its region"
                <| fun _ ->
                    let state = draft "/"

                    let references =
                        { state with
                            interaction =
                                { state.interaction with
                                    terminal =
                                        { state.interaction.terminal with
                                            FocusedKey = "composer.references"
                                            FocusedRegion = "composer" } } }

                    Expect.isTrue (ClientComposer.completionVisible state) "the focused editor offers commands"
                    Expect.isFalse (ClientComposer.completionVisible references) "a button does not own completion"

                    Expect.equal
                        (footer 80 references).text
                        "Enter References · Esc Back"
                        "the hint names the actual button action"

                    Expect.equal
                        (ClientComposer.layout 40 8 (draft "text")).supportingRows
                        1
                        "compact drafts retain the Send hint"
                testCase "draft hints follow effective send binding and focused surface"
                <| fun _ ->
                    let state = draft "Explain this code"

                    let state =
                        { state with
                            interaction =
                                { state.interaction with
                                    preferences =
                                        { state.interaction.preferences with
                                            bindings =
                                                state.interaction.preferences.bindings.Add(
                                                    KeyActionId.ComposerSend,
                                                    [ "Ctrl+S" ]
                                                ) } } }

                    Expect.equal (footer 80 state).text "Ctrl+S Send" "typing has an explicit next action"
                    let reading = footer 80 (focus "conversation" state)
                    Expect.isFalse (reading.text.Contains "Send") "reading does not advertise a composer key"
                    Expect.stringContains reading.text "Esc Back" "reading exposes its return key"
                testCase "work-area panels leave composer hints attached to the input owner"
                <| fun _ ->
                    let opened, _ =
                        ClientTransition.update
                            80
                            24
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
                    Expect.stringContains shown.text "Draft kept locally" "offline is distinct from admission"
                    Expect.equal (ClientComposer.editor state).Text "中文 draft" "presentation is read-only"

                    let focused =
                        { state with
                            interaction =
                                { state.interaction with
                                    terminal =
                                        { state.interaction.terminal with
                                            FocusedKey = "footer.reconnect"
                                            FocusedRegion = "" } } }

                    Expect.equal (footer 40 focused) shown "recovery remains available while its button has focus"
                testCase "discovery respects navigation overrides and simple symbols"
                <| fun _ ->
                    let state = draft ""

                    let preferences =
                        { state.interaction.preferences with
                            simpleSymbols = true
                            bindings =
                                state.interaction.preferences.bindings.Add(KeyActionId.ApplicationHelp, [ "Left" ]) }

                    let state =
                        { state with
                            interaction =
                                { state.interaction with
                                    preferences = preferences } }

                    Expect.isFalse (ClientComposer.canOpenSessions state) "custom Left must reach its assigned action"
                    Expect.equal (footer 80 state).text "/ commands" "no unavailable navigation shortcut is advertised"
                testCase "complete hints fit narrow windows without partial key labels"
                <| fun _ ->
                    for width in [ 20; 28; 40; 60; 80 ] do
                        let shown = footer width (draft "text")
                        Expect.equal shown.text "Enter Send" "the primary action fits the minimum window"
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
                    let crowded = TerminalLayout.calculate 40 12 6 true true true true

                    Expect.isGreaterThanOrEqual
                        crowded.workRows
                        4
                        "reading remains usable with references shell and jump"

                    Expect.equal crowded.composerGapRows 1 "symmetric padding fits after dropping the outer margin"
                    Expect.equal crowded.bottomPaddingRows 0 "outer decoration yields to work"

                    for rows in [ 6..40 ] do
                        for reference, shell, jump in [ false, false, false; true, true, true; true, false, true ] do
                            let layout = TerminalLayout.calculate 40 rows 6 true reference shell jump

                            if rows >= layout.minimumRows then
                                let allocated =
                                    layout.workRows
                                    + layout.composerRows
                                    + 2 * layout.composerGapRows
                                    + layout.bottomPaddingRows
                                    + layout.supportingRows
                                    + 1
                                    + (if reference then 1 else 0)
                                    + (if shell then 1 else 0)
                                    + (if jump then 1 else 0)

                                Expect.equal allocated rows "usable layouts never clip required controls"
                                Expect.isGreaterThanOrEqual layout.workRows 1 "at least one work row remains"
                                Expect.isGreaterThanOrEqual layout.composerRows 1 "input remains editable" ] ]
