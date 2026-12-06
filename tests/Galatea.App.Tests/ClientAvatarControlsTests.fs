module Galatea.App.ClientAvatarControlsTests

open Galatea.App.AvatarDirectorFixture
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

open Galatea.App.ClientAvatarFixture

let private hiddenInputTests =
    testList
        "hidden stage input"
        [
            for pmx in [ false; true ] do
                testCaseTask (
                    if pmx then
                        "PMX consumes ordinary input and binds stage keys"
                    else
                        "2D consumes ordinary input and binds stage keys"
                )
                <| fun () ->
                    task {
                        use packs = new Packs()
                        use companion = new CompanionScenario(Some packs.Directory, ignore)
                        use renderer = new Renderer()

                        let options =
                            {
                                Model = "/tmp/test.pmx"
                                Display = AvatarDisplay.Cell CellDisplay.Chars
                                Color = StageColor.Color
                            }

                        use view = new AvatarView(options, renderer, ignore)

                        let avatar =
                            { (if pmx then AvatarInteraction.initial else interaction) with
                                uiHidden = true
                            }

                        let idle =
                            { state false with
                                companionPacks = companion.Packs
                            }

                        let idle =
                            if pmx then
                                QueryResponseFixtures.withPmx options idle
                            else
                                idle

                        let hidden =
                            { idle with
                                interaction =
                                    { idle.interaction with
                                        avatar = Some avatar
                                    }
                            }

                        let actions = ResizeArray<ClientAction>()

                        let! stage =
                            if pmx then
                                view.RenderBackdrop(80, 24, avatar, actions.Add, ignore, palette)
                                |> Task.FromResult
                            else
                                task {
                                    companion.PublishScenario(80, 24, avatar, hidden)

                                    let! stage =
                                        companion.RenderBackdropReadyAsync(80, 24, avatar, actions.Add, palette)

                                    return Option.get stage
                                }

                        let focus =
                            { new IFocusControl with
                                member _.FocusNext() = ()
                                member _.FocusPrevious() = ()
                                member _.FocusVertical _ = ()
                                member _.FocusHorizontal _ = ()
                                member _.Focus _ = ()
                            }

                        let bindings = Bindings(focus)
                        stage.Configure |> List.iter (fun configure -> configure bindings)

                        let handle (input: string) =
                            actions.Clear()
                            let decoder = InputDecoder()

                            let decoded =
                                decoder.Feed(System.Text.Encoding.UTF8.GetBytes(input).AsSpan())
                                @ decoder.Flush()

                            for event in decoded do
                                match event with
                                | KeyInput press -> bindings.TryFind press |> Option.iter (fun run -> run ())
                                | TextInput text -> Expect.isTrue (bindings.Text.Value text) "stage consumes text"
                                | Paste text -> Expect.isTrue (bindings.Paste.Value text) "stage consumes paste"
                                | _ -> failtestf "Unexpected input %O" event

                            List.ofSeq actions

                        for input in
                            [
                                "typing"
                                " "
                                "\u001b[32u"
                                "\r"
                                "\u0010"
                                "\u001bp"
                                "\u001b[200~mcMC\u001b[201~"
                            ] do
                            Expect.isEmpty (handle input) "ordinary input does not dispatch composer actions"

                        let display =
                            if pmx then
                                StagePreferenceEdit.CyclePmxDisplay
                            else
                                StagePreferenceEdit.SetCompanionDisplay CellDisplay.Pixel

                        for input in [ "m"; "M"; "\u001b[109u"; "\u001b[109;2u" ] do
                            Expect.equal (handle input) [ ClientAction.EditStagePreferences display ] "display"

                        for input in [ "c"; "C"; "\u001b[99u"; "\u001b[99;2u" ] do
                            Expect.equal
                                (handle input)
                                [ ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor ]
                                "color"

                        for input in [ "r"; "R"; "\u001b[114u"; "\u001b[114;2u" ] do
                            Expect.equal
                                (handle input)
                                (if pmx then
                                     [ ClientAction.Avatar AvatarAction.ResetCamera ]
                                 else
                                     [])
                                "PMX reset only"

                        Expect.equal
                            (handle "\t")
                            (if pmx then
                                 [ ClientAction.Avatar AvatarAction.CycleComposition ]
                             else
                                 [])
                            "PMX keeps Tab view"

                        if pmx then
                            let fallback =
                                TerminalClientView.render
                                    {
                                        columns = 80
                                        lines = 24
                                        palette = palette
                                        pulse = 0
                                        dispatch = actions.Add


                                        terminalLink = None
                                        nextCompanionDisplay = fun display -> display.Next
                                        nextCompanionCharacter = None
                                        renderAvatar = None
                                    }
                                    hidden

                            let bindings = Bindings(focus)
                            fallback.Configure |> List.iter (fun configure -> configure bindings)

                            let binding key =
                                bindings.TryFind(KeyChord.tryParse key |> Option.get)

                            for key, action in
                                [
                                    "Left", AvatarAction.Orbit(-0.15f, 0.f)
                                    "Right", AvatarAction.Orbit(0.15f, 0.f)
                                    "Up", AvatarAction.Orbit(0.f, 0.10f)
                                    "Down", AvatarAction.Orbit(0.f, -0.10f)
                                    "+", AvatarAction.Zoom 1.f
                                    "-", AvatarAction.Zoom -1.f
                                ] do
                                actions.Clear()
                                (binding key).Value()

                                Expect.sequenceEqual
                                    actions
                                    [ ClientAction.Avatar action ]
                                    "camera key works without a backdrop"

                            Expect.isNone (binding "Shift+Left") "pan needs the rendered backdrop"
                    }
        ]

let private optionVInput =
    testCaseTask "live Option-V toggles the backdrop, while paste and ordinary composer text stay literal"
    <| fun () ->
        task {
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 12.)
            let token = timeout.Token
            let terminal = TestPresentation(84, 24)
            use fixture = new CompanionPackFixture.PackFixture()

            let idle =
                { state false with
                    companionPacks = [ fixture.Load() ]
                }

            let mutable snapshot =
                { idle with
                    interaction =
                        { idle.interaction with
                            avatar = Some interaction
                        }
                }

            let mutable backdrop = true

            let view () =
                TerminalClientView.render
                    {
                        columns = 84
                        lines = 24
                        palette = palette
                        pulse = 0
                        dispatch = fun action -> snapshot <- act action snapshot
                        terminalLink = None
                        nextCompanionDisplay = _.Next
                        nextCompanionCharacter = None
                        renderAvatar =
                            Some(fun _ _ avatar ->
                                if backdrop then
                                    let stage = Ui.empty |> Ui.focusable |> Ui.key AvatarControl.Stage.key |> Ui.fill

                                    Some(
                                        stage
                                        |> Ui.bind (fun bindings ->
                                            if avatar.uiHidden then
                                                TerminalKeys.configureStage bindings ignore ignore None),
                                        None
                                    )
                                else
                                    None)
                    }
                    snapshot

            let app, running = startView terminal view token
            let composer = ComposerControl.Editor.key

            let exercise () =
                task {
                    let! _ = terminal.WaitForBounds(composer, token)
                    app.Post(fun () -> app.Focus composer)
                    do! terminal.WaitForFocusedMetric(composer, token)
                    terminal.Push "\u001b[200~√\u001b[201~"
                    let! _ = terminal.WaitForDisplayedEditor(composer, "√", token)
                    terminal.Push "a√π"
                    let! _ = terminal.WaitForDisplayedEditor(composer, "√a√π", token)
                    terminal.Push "√"
                    do! terminal.WaitForNoBounds(composer, token)
                    app.Post(fun () -> app.Focus AvatarControl.Stage.key)
                    do! terminal.WaitForFocusedMetric(AvatarControl.Stage.key, token)
                    terminal.Push "√"
                    let! _ = terminal.WaitForDisplayedEditor(composer, "√a√π", token)

                    app.Post(fun () ->
                        backdrop <- false
                        app.Focus composer)

                    do! terminal.WaitForFocusedMetric(composer, token)
                    terminal.Push "√"
                    let! _ = terminal.WaitForDisplayedEditor(composer, "√a√π√", token)
                    return ()
                }

            do! Galatea.TestSupport.withAsyncCleanup exercise (fun () -> stopView app running)
        }

let private hintTests =
    testList
        "hidden UI hints"
        [
            for pmx in [ false; true ] do
                testCase (
                    if pmx then
                        "3D retains camera hints"
                    else
                        "2D advertises poking without camera controls"
                )
                <| fun () ->
                    use fixture = new CompanionPackFixture.PackFixture()

                    let snapshot =
                        { state false with
                            companionPacks = [ fixture.Load() ]
                        }

                    let snapshot =
                        if pmx then
                            snapshot
                            |> QueryResponseFixtures.withPmx
                                {
                                    Model = "/tmp/test.pmx"
                                    Display = (AvatarDisplay.Cell CellDisplay.Chars)
                                    Color = StageColor.Color
                                }
                        else
                            snapshot

                    let snapshot =
                        { snapshot with
                            interaction =
                                { snapshot.interaction with
                                    avatar =
                                        Some
                                            { AvatarInteraction.initial with
                                                uiHidden = true
                                            }
                                }
                        }

                    let actions = ResizeArray<ClientAction>()

                    let element =
                        TerminalClientView.render
                            {
                                columns = 84
                                lines = 24
                                palette = palette
                                pulse = 0
                                dispatch = actions.Add


                                terminalLink = None
                                nextCompanionDisplay = fun display -> display.Next
                                nextCompanionCharacter = Some "claude"
                                renderAvatar = Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None))
                            }
                            snapshot

                    let cells = draw 84 24 element
                    let text = String.concat "" [ for col in 0..83 -> cells[col, 23].Text ]
                    Expect.stringContains text "Esc show UI" "restore hint"
                    Expect.isFalse (text.Contains "Space pause") "manual pause is absent"
                    Expect.stringContains text "m display" "shared display"
                    Expect.stringContains text "c color" "both stages show the color shortcut"
                    Expect.equal (text.Contains "[Tab view]") pmx "PMX composition only"
                    Expect.equal (text.Contains "[Tab next]") (not pmx) "character selection belongs to 2D"
                    Expect.equal (text.Contains "[r reset]") pmx "PMX camera reset only"

                    let bounds =
                        {
                            X = 0
                            Y = 0
                            Width = 84
                            Height = 24
                        }

                    let tree = UiLayout.arrange UiViewState.Empty "" element bounds bounds

                    let focus =
                        { new IFocusControl with
                            member _.FocusNext() = ()
                            member _.FocusPrevious() = ()
                            member _.FocusVertical _ = ()
                            member _.FocusHorizontal _ = ()
                            member _.Focus _ = ()
                        }

                    let restore = ClientAction.Avatar(AvatarAction.SetUiHidden false)

                    let display =
                        if pmx then
                            StagePreferenceEdit.CyclePmxDisplay
                        else
                            StagePreferenceEdit.SetCompanionDisplay CellDisplay.Pixel

                    for key, action in
                        [
                            yield "stage.restore", restore
                            yield "stage.display", ClientAction.EditStagePreferences display
                            yield "stage.color", ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor
                            if pmx then
                                yield "stage.view", ClientAction.Avatar AvatarAction.CycleComposition
                                yield "stage.reset", ClientAction.Avatar AvatarAction.ResetCamera
                            else
                                yield
                                    "stage.next",
                                    ClientAction.EditStagePreferences(
                                        StagePreferenceEdit.SetCompanionCharacter "claude"
                                    )
                        ] do
                        let node = UiLayout.tryFind (fun node -> node.Element.Key = key) tree |> Option.get
                        let hits = UiLayout.pathAt node.Bounds.X node.Bounds.Y tree |> Option.get
                        Expect.equal (List.last hits).Element.Key key "chip is the actual hit target"
                        let bindings = Bindings(focus, node.Bounds)
                        node.Element.Configure |> List.iter (fun configure -> configure bindings)
                        actions.Clear()

                        bindings.Click.Value
                            {
                                Column = node.Bounds.X
                                Row = node.Bounds.Y
                                LocalColumn = 0
                                LocalRow = 0
                                Bounds = node.Bounds
                                Button = Left
                                Modifiers = Modifiers.None
                                ClickCount = 1
                            }

                        Expect.sequenceEqual actions [ action ] "each chip dispatches its own action"

                    let bindings = Bindings(focus)
                    element.Configure |> List.iter (fun configure -> configure bindings)

                    for chord, action in
                        [
                            "Esc", ClientAction.Escape
                            "Alt+V", ClientAction.Avatar AvatarAction.ToggleUiOverlay
                        ] do
                        actions.Clear()
                        bindings.TryFind(KeyChord.tryParse chord |> Option.get).Value()
                        Expect.sequenceEqual actions [ action ] "restore key"

                        Expect.isFalse
                            (act action snapshot).interaction.avatar.Value.uiHidden
                            "restore leaves the stage"

            testCase "The hidden stage reserves space for copy feedback and restores the subtitle after expiry"
            <| fun () ->
                let idle =
                    state false
                    |> withItems [ item "answer" ItemKind.Assistant ItemState.Complete "Standing by." None ]
                    |> ClientPresentation.present (Set.singleton "main") None

                let hidden =
                    { idle with
                        interaction =
                            { idle.interaction with
                                avatar = Some { interaction with uiHidden = true }
                            }
                    }

                let stageBar width snapshot =
                    TerminalClientView.render
                        {
                            columns = width
                            lines = 24
                            palette = palette
                            pulse = 0
                            dispatch = ignore
                            terminalLink = None
                            nextCompanionDisplay = _.Next
                            nextCompanionCharacter = Some "claude"
                            renderAvatar = Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None))
                        }
                        snapshot

                let expectBar width (message: string) tone snapshot =
                    let cells = stageBar width snapshot |> draw width 24
                    let row = cells.RowText 23
                    Expect.stringContains row (" · " + message) "the notice is visible in the bottom bar"

                    Expect.equal
                        cells[row.IndexOf(message, StringComparison.Ordinal), 23].Style.Foreground
                        tone
                        "notice color"

                let update event snapshot =
                    ClientTransition.update 0L event snapshot |> fst

                let pending = update (ClientEvent.Act(ClientAction.Copy "selection")) idle

                let pending =
                    { pending with
                        interaction =
                            { pending.interaction with
                                avatar = hidden.interaction.avatar
                            }
                    }

                let finish (pending: ClientSnapshot) result =
                    let operation = pending.interaction.clipboardPending.Value.operation
                    update (ClientEvent.ClipboardFinished(operation, "main", result)) pending

                let copied = finish pending (Ok ClipboardDelivery.Native)
                expectBar 36 "Copied." palette.Accent copied
                let id = ClientFeedback.confirmationId copied.feedback |> Option.get
                expectBar 80 "Standing by." palette.Foreground (update (ClientEvent.ConfirmationExpired id) copied)

                expectBar
                    80
                    "Copy request sent to terminal."
                    palette.Accent
                    (finish pending (Ok ClipboardDelivery.Terminal))

                let failed = finish pending (Error "Clipboard busy.")
                expectBar 36 "Clipboard busy." palette.Error failed

                let frame = update (ClientEvent.FrameCopyRequested "selection") hidden
                let retry = finish frame (Error "Clipboard busy.")

                for width in 36..43 do
                    let element = stageBar width retry
                    let row = (draw width 24 element).RowText 23
                    Expect.stringContains row "[Esc show UI] [Retry copy] · Clip" "both actions and the error fit"

                    let bounds =
                        {
                            X = 0
                            Y = 0
                            Width = width
                            Height = 24
                        }

                    let tree = UiLayout.arrange UiViewState.Empty "" element bounds bounds
                    let x = row.IndexOf("[Retry copy]", StringComparison.Ordinal)

                    for column in x .. x + "[Retry copy]".Length - 1 do
                        let hit = UiLayout.pathAt column 23 tree |> Option.get |> List.last
                        Expect.equal hit.Element.Key "copy.frame.retry" "the visible chip is clickable"

                expectBar
                    80
                    "Standing by."
                    palette.Foreground
                    { failed with
                        feedback = ClientFeedback.dismiss failed.feedback
                    }

            testCase "2D Tab stays bound in fallback and after the last chip is clipped"
            <| fun () ->
                let idle = state false

                let snapshot =
                    { idle with
                        interaction =
                            { idle.interaction with
                                avatar = Some { interaction with uiHidden = true }
                            }
                    }

                let actions = ResizeArray<ClientAction>()

                let next =
                    ClientAction.EditStagePreferences(StagePreferenceEdit.SetCompanionCharacter "claude")

                for width, backdrop, candidate, showNext in
                    [
                        80, false, Some "claude", true
                        38, true, Some "claude", false
                        80, true, None, false
                        80, false, None, false
                    ] do
                    let element =
                        TerminalClientView.render
                            {
                                columns = width
                                lines = 24
                                palette = palette
                                terminalLink = None
                                pulse = 0
                                dispatch = actions.Add
                                nextCompanionDisplay = _.Next
                                nextCompanionCharacter = candidate
                                renderAvatar =
                                    if backdrop then
                                        Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None))
                                    else
                                        None
                            }
                            snapshot

                    let cells = draw width 24 element
                    let text = String.concat "" [ for col in 0 .. width - 1 -> cells[col, 23].Text ]
                    Expect.isTrue (text.Contains "[m display]" && text.Contains "[c color]") "earlier chips fit"
                    Expect.equal (text.Contains "[Tab next]") showNext "next chip follows the shared controls"

                    let decoder = InputDecoder()
                    let bindings = elementBindings element
                    actions.Clear()

                    for event in decoder.Feed([| 0x09uy |].AsSpan()) do
                        match event with
                        | KeyInput press -> bindings.TryFind press |> Option.iter (fun run -> run ())
                        | _ -> failtestf "Unexpected Tab event %O" event

                    Expect.sequenceEqual actions (candidate |> Option.map (fun _ -> next) |> Option.toList) "Tab action"
        ]

let private settingsTests =
    testList
        "config"
        [
            testCaseTask "Concurrent setup and client preference edits merge on the latest locked file"
            <| fun () ->
                Fixtures.withDirectory "preferences-merge" (fun directory ->
                    task {
                        let path = Path.Combine(directory, "tui.json")
                        let baseline = ClientPreferences.defaults

                        let pin =
                            { baseline.companion with
                                Mode = CompanionMode.Character "claude"
                            }

                        let edited =
                            { baseline with
                                notifications = NotificationMode.Off
                                backdropDim = 30
                                companion =
                                    { baseline.companion with
                                        Display = CellDisplay.Pixel
                                        Color = StageColor.Mono
                                        Emotes = false
                                    }
                            }

                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        use release = new ManualResetEventSlim()

                        let locked =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let client =
                            Task.Run(fun () ->
                                ClientPreferences.update path (fun disk ->
                                    locked.SetResult()
                                    release.Wait(timeout.Token)
                                    ClientPreferences.mergeEdit baseline edited disk))

                        do! locked.Task.WaitAsync timeout.Token

                        let started =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let setup =
                            task {
                                started.SetResult()
                                return! (SetupCommand.services directory false).saveCompanion baseline.companion pin
                            }

                        do! started.Task.WaitAsync timeout.Token
                        do! Task.Delay(75, timeout.Token)
                        release.Set()
                        let! first = client
                        Expect.equal first (Ok edited) "client edits saved"
                        let! merged = setup

                        let expected =
                            { edited with
                                companion =
                                    { edited.companion with
                                        Mode = pin.Mode
                                    }
                            }

                        Expect.equal merged (Ok expected) "setup merges its pin after the active transaction"
                        Expect.equal (ClientPreferences.load path) (Ok expected) "all field edits survive on disk"

                        File.Delete(path + ".lock")
                        File.CreateSymbolicLink(path + ".lock", path) |> ignore
                        Expect.isError (ClientPreferences.update path id) "refuses a linked lock file"
                    })
            testCase "client choices cycle sorted packs display and emotes and persist atomically"
            <| fun () ->
                use packs = new Packs()

                let mutable snapshot =
                    { state false with
                        companionPacks = CompanionCatalog.discover CancellationToken.None packs.Directory |> fst
                    }

                let step field =
                    let pending, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.Act(ClientAction.StepSetting(FormField.Companion field, 1)))
                            snapshot

                    let id, updated =
                        effects
                        |> List.pick (function
                            | ClientEffect.SavePreferences(id, preferences) -> Some(id, preferences)
                            | _ -> None)

                    ClientPreferences.save packs.Preferences updated |> ok

                    snapshot <-
                        ClientTransition.update 0L (ClientEvent.PreferencesSaved(id, Ok updated)) pending
                        |> fst

                    Expect.equal (ClientPreferences.load packs.Preferences |> ok) snapshot.preferences "persisted"

                for expected in
                    [
                        CompanionMode.Character "claude"
                        CompanionMode.Character "deepseek"
                        CompanionMode.Off
                        CompanionMode.Auto
                    ] do
                    step CompanionSettingField.Character
                    Expect.equal snapshot.preferences.companion.Mode expected "sorted cycle"

                for expected in [ CellDisplay.Pixel; CellDisplay.Braille; CellDisplay.Chars ] do
                    step CompanionSettingField.Display
                    Expect.equal snapshot.preferences.companion.Display expected "display cycle"

                for expected in [ StageColor.Mono; StageColor.Color ] do
                    step CompanionSettingField.Color
                    Expect.equal snapshot.preferences.companion.Color expected "color cycle"

                    Expect.equal snapshot.preferences.companion.Display CellDisplay.Chars "color leaves geometry alone"

                step CompanionSettingField.Emotes
                Expect.isFalse snapshot.preferences.companion.Emotes "emotes off"
        ]


let tests =
    testList "client avatar controls/unit" [ optionVInput; hiddenInputTests; hintTests; settingsTests ]
