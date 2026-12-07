module Galatea.App.ClientThemeTests

open System.Collections.Immutable
open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private caps depth background =
    { TerminalCapabilities.Unknown with
        Background = background
        Output =
            { TerminalCapabilities.Unknown.Output with
                ColorDepth = depth
            }
    }

let private palette theme =
    TerminalTheme.resolve theme (caps TrueColor None)

let private quantized =
    function
    | Rgb(r, g, b) ->
        let r, g, b = ColorPalette.to256 (r, g, b) |> ColorPalette.rgbOfIndex
        Rgb(r, g, b)
    | color -> color

let private readable depth foreground background =
    for convert in (if depth = Palette256 then [ id; quantized ] else [ id ]) do
        Expect.isGreaterThanOrEqual
            (TerminalTheme.contrast (convert foreground) (convert background))
            4.5
            (sprintf "%O on %O" foreground background)

let private transparentBackdrop (p: TerminalPalette) =
    { p with
        Background = Default
        KeycapBackground = Default
        SlashCommandBackground = Default
        FindMatchBackground = Default
        FindHighlightBackground = Default
    }

let private previewWizard (stagePack: CompanionPack) theme =
    let preferences =
        { ClientPreferences.defaults with
            theme = theme
            companion =
                { CompanionOptions.defaults with
                    Mode = CompanionMode.Character stagePack.Id
                }
        }

    let state =
        { ClientState.create "" "main" with
            preferences = preferences
            companionPacks = [ stagePack ]
        }

    let wizard, _ =
        SetupWizard.start
            { state.setupData with
                preferences =
                    { preferences with
                        avatar = Some(AvatarSettingFields.defaultsForModel "/tmp/preview.pmx")
                    }
            }

    state,
    { wizard with
        settings = SetupWizard.LoadFailed "Host unavailable."
    }

let private stagePack (fixture: CompanionPackFixture.PackFixture) =
    fixture.Manifest(
        CompanionPackFixture.manifest
            .Replace("\"id\":\"deepseek\"", "\"id\":\"theme-preview\"")
            .Replace("\"display_name\":\"Whale\"", "\"display_name\":\"Preview\"")
    )

    fixture.Load()

let private drawAt focused hover width height theme element =
    let bounds =
        {
            X = 0
            Y = 0
            Width = width
            Height = height
        }

    let tree = UiLayout.arrange UiViewState.Empty focused element bounds bounds
    let buffer = CellBuffer(width, height)

    UiDraw.draw
        (TerminalTheme.theme theme)
        (UiPrepare.update UiViewState.Empty tree)
        focused
        (Collections.Generic.HashSet<Arranged>(HashIdentity.Reference))
        hover
        Style.Default
        buffer
        tree
    |> ignore

    buffer

let private draw width height theme element =
    drawAt "" ValueNone width height theme element

let private entry text =
    {
        id = "answer"
        kind = TranscriptKind.AssistantMessage
        summary = TranscriptSummary.plain ""
        text = text
        readFailed = false
        state = ItemState.Complete
        complete = true
        expanded = true
    }

let private withStage exercise =
    task {
        use stop = new Threading.CancellationTokenSource()

        let stage =
            StageController.Stage(
                TestTerminalDevice(80, 24),
                None,
                ignore,
                (fun f -> task { f () }),
                ignore,
                AvatarView.create,
                None,
                stop.Token
            )

        do!
            Galatea.TestSupport.withAsyncCleanup (fun () -> task { exercise stage }) (fun () ->
                task {
                    stop.Cancel()
                    do! stage.StopCompanion()
                    do! stage.Completion
                })
    }

let private act action state =
    ClientTransition.update 0L (ClientEvent.Act action) state

let private pick action (state: ClientSnapshot) =
    act (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.ChoicePicker action)) state

let private picker (state: ClientSnapshot) =
    match state.panel with
    | Some {
               state = PanelPage.ChoicePicker picker
           } -> picker
    | _ -> failtest "Expected an active choice picker"

let private finishThemeSave expected (pending: ClientSnapshot, effects) =
    match effects with
    | [ ClientEffect.SavePreferences(id, prefs) ] ->
        Expect.equal prefs.theme expected "one write with the selected theme"
        Expect.notEqual pending.preferences.theme expected "saved preference waits for acknowledgement"
        Expect.equal (ClientState.displayedTheme pending) expected "preview survives closing the picker"

        let saved, effects =
            ClientTransition.update 0L (ClientEvent.PreferencesSaved(id, Ok prefs)) pending

        Expect.equal saved.preferences.theme expected "committed theme"
        Expect.isNone saved.preferencesPending "writer released"

        Expect.equal
            saved.feedback.transient
            (Some(
                "Theme set to "
                + (SettingChoices.describeTheme saved.customThemes expected |> fst)
                + "."
            ))
            "save confirmation"

        Expect.isEmpty effects "theme save leaves the avatar alone"
        saved
    | _ -> failtestf "Expected one preference save, got %O" effects

let private unknownTheme =
    "Unknown theme. Choose auto, dark, light, or place VS Code theme JSON files in <GALATEA_HOME>/themes/."

let private withThemes exercise =
    let root = Directory.CreateTempSubdirectory("galatea-theme-tests-")

    try
        let themes = root.CreateSubdirectory("themes")
        exercise themes.FullName
    finally
        root.Delete true

let tests =
    testList
        "client themes/unit"
        [
            testCase "theme preferences round trip, omit Auto, decode strictly and merge independent edits"
            <| fun () ->
                let root =
                    Path.Combine(Path.GetTempPath(), "galatea-theme-" + Guid.NewGuid().ToString("N"))

                Directory.CreateDirectory root |> ignore

                try
                    let path = Path.Combine(root, "tui.json")
                    let baseline = ClientPreferences.defaults
                    File.WriteAllText(path, "{}")
                    Expect.equal (ClientPreferences.load path) (Ok baseline) "old preferences"

                    for theme in ClientTheme.ordered @ [ ClientTheme.Custom "tokyo-night" ] do
                        let edited = { baseline with theme = theme }
                        Expect.equal (ClientPresentationFixture.savePreferences path edited) (Ok()) "save"
                        Expect.equal (ClientPreferences.load path) (Ok edited) "reload"
                        use json = JsonDocument.Parse(File.ReadAllText path)

                        Expect.equal
                            (fst (json.RootElement.TryGetProperty "theme"))
                            (theme <> ClientTheme.Auto)
                            "omit Auto"

                        let latest =
                            { baseline with
                                notifications = NotificationMode.Off
                            }

                        Expect.equal
                            (ClientPreferences.mergeEdit baseline edited latest)
                            { latest with theme = theme }
                            "merge changed theme with latest notification"

                        Expect.equal
                            (ClientPreferences.mergeEdit baseline latest edited)
                            { latest with theme = theme }
                            "preserve another writer's theme"

                    for json in
                        [
                            "{\"theme\":null}"
                            "{\"theme\":0}"
                            "{\"theme\":true}"
                            "{\"theme\":{}}"
                            "{\"theme\":\"../evil\"}"
                            "{\"theme\":\"UPPER\"}"
                            "{\"theme\":\"\"}"
                            "{\"theme\":\"a..b\"}"
                            "{\"theme\":\"_base\"}"
                            "{\"theme\":\"auto\",\"theme\":\"auto\"}"
                        ] do
                        File.WriteAllText(path, json)
                        Expect.isError (ClientPreferences.load path) json
                finally
                    Directory.Delete(root, true)

            testCase "VS Code swatches, dotted scope precedence and resource-free built-ins"
            <| fun () ->
                let json =
                    """{ // comment
                 "type":"dark","colors":{"editor.background":"#000","editor.foreground":"#ffffff"},
                 "tokenColors":[
                   {"scope":["string, constant","variable"],"settings":{"foreground":"#123"}},
                   {"scope":"string.quoted","settings":{"foreground":"#f008"}},
                   {"scope":"string","settings":{"foreground":"#8a9"}},
                   {"scope":"string.quoted, keyword","settings":{"foreground":"#FF000080"}},],}"""

                let data = VsCodeTheme.parse json |> Result.defaultWith failtest

                Expect.equal
                    (VsCodeTheme.tryToken data "string.quoted.single" |> Option.get).alpha
                    (128. / 255.)
                    "last equally specific foreground wins"

                Expect.equal
                    (VsCodeTheme.tryToken data "string.foo" |> Option.get).color
                    (Rgb(136uy, 170uy, 153uy))
                    "dotted prefix"

                Expect.equal
                    (VsCodeTheme.tryToken data "constant" |> Option.get).color
                    (Rgb(17uy, 34uy, 51uy))
                    "comma inside array selector"

                Expect.isNone (VsCodeTheme.tryToken data "stringish") "whole scope components"

                Expect.equal (VsCodeTheme.hex "#f008").alpha (136. / 255.) "short alpha"

                Expect.equal
                    (VsCodeTheme.tryToken data "keyword"
                     |> Option.get
                     |> VsCodeTheme.composite (Rgb(0uy, 0uy, 255uy)))
                    (Rgb(128uy, 0uy, 127uy))
                    "alpha over supplied target"

                for bad in [ "#12"; "#abcdz0"; "ABCDEF"; "#1234567" ] do
                    Expect.throwsT<FormatException> (fun () -> VsCodeTheme.hex bad |> ignore) bad

                Expect.isError
                    (VsCodeTheme.parse """{"name":"\uDEAD","colors":{"editor.background":"#fff"}}""")
                    "unpaired surrogate"

                Expect.isError (VsCodeTheme.parse "{") "malformed JSON"
                let resources = typeof<ClientTheme>.Assembly.GetManifestResourceNames()

                Expect.isEmpty
                    (resources
                     |> Array.filter (fun n ->
                         n.Contains("theme", StringComparison.OrdinalIgnoreCase)
                         && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
                    "no embedded themes"

                for theme, data in [ ClientTheme.Dark, BuiltInThemes.dark; ClientTheme.Light, BuiltInThemes.light ] do
                    let p = palette theme
                    Expect.equal (Array.distinct p.GroupColors).Length 5 "five distinct member hues"
                    Expect.equal p.CursorColor data.colors["terminalCursor.foreground"].color "upstream cursor"
                    Expect.equal p.Selection data.colors["button.background"].color "upstream button"

            testCase "discovery merges JSONC, TextMate and semantic colors and isolates broken files"
            <| fun () ->
                withThemes (fun root ->
                    let path name = Path.Combine(root, name)
                    let write name (json: string) = File.WriteAllText(path name, json)

                    write
                        "_base.json"
                        """{
                    "name":"Parent", "type":"hc-black",
                    "colors":{"editor.background":"#000","panel.background":"#111111"},
                    "tokenColors":[{"settings":{"foreground":"#dedede","background":"#222"}},
                                  {"scope":["comment, keyword"],"settings":{"foreground":"#aaa"}}],
                    "semanticTokenColors":{"function":"#abc","variable":{"foreground":"#eee"}}}"""

                    write
                        "Tokyo-Night.json"
                        """{ // local overrides
                    "include":"./_base.json","name":"  Tokyo\nNight  ",
                    "colors":{"list.hoverBackground":"#fff1","button.background":"#3080ff80"},
                    "tokenColors":[{"scope":"keyword","settings":{"foreground":"#fca"}},{}],
                    "semanticTokenColors":{"function":{"foreground":"#fed"}},}"""

                    write
                        "paper.json"
                        """{"colors":{"editor.background":"#fff","editor.foreground":"#222"},
                    "semanticTokenColors":{"keyword":"#240036","function":{"foreground":"#003344"},"regexp":"#480011"}}"""

                    write "global.json" """{"tokenColors":[{"settings":{"background":"#fff","foreground":"#000"}}]}"""
                    write "loop.json" """{"include":"./_loop.json"}"""
                    write "_loop.json" """{"include":"loop.json"}"""
                    write "escape.json" """{"include":"../escape.json"}"""
                    write "package.json" """{"name":"package"}"""
                    write "broken.json" "{"
                    write "bad-hex.json" """{"colors":{"editor.background":"#nope"}}"""
                    write "huge.json" (String(' ', 524289))

                    for name in [ "auto"; "dark"; "light" ] do
                        write
                            (name + ".json")
                            """{"colors":{"editor.background":"#111111","editor.foreground":"#eeeeee"}}"""

                    File.CreateSymbolicLink(path "linked.json", path "_base.json") |> ignore
                    write "linked-parent.json" """{"include":"linked.json"}"""
                    let discovered, warnings = VsCodeTheme.discover (Some root)
                    let catalog = VsCodeTheme.catalog discovered

                    Expect.equal
                        (catalog.Keys |> Seq.toList)
                        [ "global"; "paper"; "tokyo-night" ]
                        "valid siblings survived"

                    for file in
                        [
                            "loop"
                            "escape"
                            "package"
                            "broken"
                            "bad-hex"
                            "huge"
                            "auto"
                            "dark"
                            "light"
                            "linked"
                            "linked-parent"
                        ] do
                        Expect.isTrue
                            (warnings
                             |> List.exists (fun w -> w.StartsWith(file + ".json:", StringComparison.Ordinal)))
                            file

                    Expect.hasLength warnings 11 "one diagnostic per skipped entry, hidden bases are silent"
                    let tokyo = catalog["tokyo-night"]
                    Expect.equal tokyo.name "TokyoNight" "single-line display name"
                    Expect.isFalse tokyo.isLight "inherited high contrast dark"
                    Expect.equal tokyo.data.globalForeground (Some(VsCodeTheme.hex "#dedede")) "inherited global ink"
                    Expect.equal tokyo.data.scopes["keyword"] (VsCodeTheme.hex "#fca") "child scope wins"
                    Expect.equal tokyo.data.scopes["comment"] (VsCodeTheme.hex "#aaa") "parent scope retained"
                    Expect.equal tokyo.data.semanticTokens["function"] (VsCodeTheme.hex "#fed") "child semantic wins"

                    Expect.equal
                        tokyo.data.semanticTokens["variable"]
                        (VsCodeTheme.hex "#eee")
                        "parent semantic retained"

                    Expect.equal tokyo.data.colors["button.background"] (VsCodeTheme.hex "#3080ff80") "alpha preserved"

                    for theme in discovered do
                        let p =
                            TerminalTheme.resolveWith catalog (ClientTheme.Custom theme.id) (caps TrueColor None)

                        match theme.id with
                        | "paper" ->
                            Expect.isTrue theme.isLight "inferred light canvas"
                            Expect.equal p.Keyword (VsCodeTheme.hex "#240036").color "semantic string"
                            Expect.equal p.Function (VsCodeTheme.hex "#003344").color "semantic object"
                            Expect.equal p.Regex (VsCodeTheme.hex "#480011").color "regexp"
                        | "global" ->
                            Expect.isTrue theme.isLight "inferred from global TextMate background"
                            Expect.equal p.Background (VsCodeTheme.hex "#fff").color "scope-less canvas"
                        | _ -> Expect.equal p.Surface (VsCodeTheme.hex "#111").color "panel surface fallback")

            testCase "discovery reports duplicate IDs when distinct on-disk names differ only by case"
            <| fun () ->
                withThemes (fun root ->
                    let dir = Directory.CreateDirectory(Path.Combine(root, "duplicates"))

                    for name in [ "Sample.json"; "sample.json" ] do
                        File.WriteAllText(
                            Path.Combine(dir.FullName, name),
                            """{"colors":{"editor.background":"#111"}}"""
                        )

                    let found, warnings = VsCodeTheme.discover (Some dir.FullName)
                    Expect.equal (found |> List.map _.id) [ "sample" ] "one normalized ID"

                    if dir.GetFiles().Length = 2 then
                        Expect.equal found.Head.fileName "Sample.json" "ordinal first file wins"
                        Expect.equal warnings [ "sample.json: Duplicate theme ID." ] "second entry diagnosed"
                    else
                        Expect.isEmpty warnings "single directory entry")

            testCase "semantic token colors alone define a discoverable theme"
            <| fun () ->
                withThemes (fun root ->
                    let json = """{"semanticTokenColors":{"keyword":"#abc"}}"""
                    let data = VsCodeTheme.parse json |> Result.defaultWith failtest
                    Expect.equal data.semanticTokens["keyword"] (VsCodeTheme.hex "#abc") "semantic swatch"
                    File.WriteAllText(Path.Combine(root, "semantic.json"), json)

                    File.WriteAllText(
                        Path.Combine(root, "textmate.json"),
                        """{"tokenColors":[{"scope":"keyword","settings":{"foreground":"#abc"}}]}"""
                    )

                    let found, warnings = VsCodeTheme.discover (Some root)
                    Expect.isEmpty warnings "both themes accepted"
                    let catalog = VsCodeTheme.catalog found

                    let resolve id =
                        TerminalTheme.resolveWith catalog (ClientTheme.Custom id) (caps TrueColor None)

                    Expect.equal catalog["semantic"].data data "discovery retained the parsed semantic theme"
                    let p = resolve "semantic"

                    Expect.equal
                        p.Keyword
                        (resolve "textmate").Keyword
                        "same contrast-adjusted ink from either token format"

                    readable p.ColorDepth p.Keyword p.SelectionTint)

            testCase "directory discovery enforces ordinal limit, containment, depth and linked directory boundaries"
            <| fun () ->
                Expect.equal (VsCodeTheme.discover None) ([], []) "no home"

                withThemes (fun root ->
                    let path name = Path.Combine(root, name)
                    Expect.equal (VsCodeTheme.discover (Some(path "absent"))) ([], []) "no directory"
                    let outside = root + "-other"
                    Directory.CreateDirectory outside |> ignore

                    try
                        File.WriteAllText(
                            Path.Combine(outside, "a.json"),
                            """{"colors":{"editor.background":"#fff"}}"""
                        )

                        Directory.CreateSymbolicLink(path "alias", outside) |> ignore
                        Expect.isError (VsCodeTheme.loadFile root (Path.Combine(outside, "a.json"))) "sibling prefix"
                        Expect.isError (VsCodeTheme.loadFile root (path "alias/a.json")) "nested link"
                        File.WriteAllText(path "leaf.json", """{"colors":{"editor.background":"#fff"}}""")

                        Expect.isError
                            (VsCodeTheme.loadFile root (path "alias/../leaf.json"))
                            "traversal via intermediate link"

                        let found, warnings = VsCodeTheme.discover (Some(path "alias/"))
                        Expect.isEmpty found "root link"
                        Expect.hasLength warnings 1 "root warning"
                    finally
                        Directory.Delete(outside, true)

                    for i in 0..4 do
                        File.WriteAllText(
                            path $"_layer{i}.json",
                            if i = 4 then
                                """{"colors":{"editor.background":"#000"}}"""
                            else
                                sprintf """{"include":"_layer%d.json"}""" (i + 1)
                        )

                    Expect.isOk (VsCodeTheme.loadFile root (path "_layer0.json")) "four include edges"
                    File.WriteAllText(path "long.json", """{"include":"_layer0.json"}""")
                    Expect.isError (VsCodeTheme.loadFile root (path "long.json")) "fifth include refused"

                    for i in 66..-1..0 do
                        File.WriteAllText(path (sprintf "%02d.json" i), """{"colors":{"editor.foreground":"#fff"}}""")

                    let found, warnings = VsCodeTheme.discover (Some root)

                    Expect.equal
                        (found |> List.map _.id)
                        [ for i in 0..63 -> sprintf "%02d" i ]
                        "first 64 in ordinal order"

                    Expect.hasLength warnings 1 "one scan-limit diagnostic")

            testCaseTask "open pickers refresh, preview edited custom data and roll back after Escape"
            <| fun () ->
                withStage (fun stage ->
                    withThemes (fun root ->
                        let path = Path.Combine(root, "tokyo-night.json")

                        let write color =
                            File.WriteAllText(
                                path,
                                sprintf """{"name":"Tokyo Night","colors":{"editor.background":"%s"}}""" color
                            )

                        let discover state =
                            let themes, diagnostics = VsCodeTheme.discover (Some root)

                            ClientTransition.update 0L (ClientEvent.ThemesDiscovered(themes, diagnostics)) state
                            |> fst

                        let state = ClientState.create "" "main"
                        let capabilities = caps TrueColor None
                        stage.ConfigureTerminal capabilities

                        let frame state =
                            stage.BeforeFrame(state, DirectorInput.project state) |> ignore
                            let palette, _, _, _ = stage.PrepareFrame state
                            palette

                        let config, configEffects = act (ClientAction.OpenPanel PanelKind.Settings) state
                        Expect.contains configEffects ClientEffect.ReloadThemes "Config discovers themes"

                        for dock, effects in
                            [
                                act (ClientAction.OpenThemePicker None) state
                                act (ClientAction.OpenSettingChoice FormField.Theme) config
                            ] do
                            Expect.contains effects ClientEffect.ReloadThemes "opening picker reloads"
                            write "#162130"
                            let loaded = discover dock
                            let option = (picker loaded).options |> List.last
                            Expect.equal option.label "Tokyo Night" "picker updated after opening"

                            Expect.equal
                                option.description
                                "Custom dark VS Code theme · tokyo-night.json"
                                "source and polarity"

                            let selected, _ = pick (ChoicePickerAction.Select option.key) loaded
                            let original = frame selected
                            Expect.equal original.Background (VsCodeTheme.hex "#162130").color "custom live preview"
                            write "#101c2f"
                            let updated = discover selected

                            Expect.equal
                                (frame updated).Background
                                (VsCodeTheme.hex "#101c2f").color
                                "cache invalidated"

                            Expect.isTrue
                                (obj.ReferenceEquals(frame updated, frame updated))
                                "steady-state frames reuse palette"

                            let restored, _ = act ClientAction.Escape updated
                            Expect.equal (frame restored) (palette ClientTheme.Auto) "Escape restores native canvas"

                        let loaded = discover state
                        let typed, _ = act (ClientAction.TypeComposerText "/theme ToKyO-NiGhT") loaded
                        let custom = ClientTheme.Custom "tokyo-night"
                        let saved = act ClientAction.ComposerEnter typed |> finishThemeSave custom
                        File.Delete path
                        let missing = discover saved
                        Expect.equal missing.preferences.theme custom "removed theme stays saved"

                        Expect.equal
                            (SettingChoices.describeTheme missing.customThemes custom |> fst)
                            "tokyo-night (missing)"
                            "Config row label"

                        Expect.equal (frame missing) (palette ClientTheme.Auto) "missing theme falls back to Auto"

                        act (ClientAction.OpenThemePicker(Some "dark")) missing
                        |> finishThemeSave ClientTheme.Dark
                        |> ignore

                        let diagnostics = ClientEvent.ThemesDiscovered([], [ "broken.json"; "broken.json" ])
                        let warned, _ = ClientTransition.update 0L diagnostics missing
                        let repeated, _ = ClientTransition.update 0L diagnostics warned
                        Expect.equal warned.themeDiagnostics [ "broken.json" ] "deduplicated"
                        Expect.equal repeated.feedback warned.feedback "repeat scans do not re-announce warnings"
                        let cleared = discover repeated
                        Expect.isEmpty cleared.themeDiagnostics "repaired catalog clears warnings"
                        let _, reload = act ClientAction.ReloadSettings cleared
                        Expect.contains reload ClientEffect.ReloadThemes "/reload refreshes local catalog"
                        Expect.contains reload ClientEffect.ReloadCompanionPacks "/reload refreshes companion packs"))

            testCase "built-in palettes control OSC cursor set and reset at both rich color depths"
            <| fun () ->
                let plain = Frame.Create(CellBuffer(1, 1), ValueNone)

                for depth in [ TrueColor; Palette256 ] do
                    let capabilities = caps depth (Some(12uy, 16uy, 24uy))

                    for theme in ClientTheme.ordered do
                        let p = TerminalTheme.resolve theme capabilities

                        let frame =
                            { plain with
                                CursorColor = (TerminalTheme.theme p).CursorColor
                            }

                        let expected = if theme = ClientTheme.Light then "#F06B79" else "#FF8CD9"

                        Expect.stringContains
                            (FrameOutput.render capabilities.Output (ValueSome plain) frame)
                            ("\u001b]12;" + expected)
                            "set"

                        Expect.stringContains
                            (FrameOutput.render capabilities.Output (ValueSome frame) plain)
                            "\u001b]112"
                            "reset"

            testCase "visiting another Session restores a functional standalone picker"
            <| fun () ->
                let state = ClientState.create "" "main"
                let dock, _ = act (ClientAction.OpenThemePicker None) state

                let visited, _ =
                    act (ClientAction.VisitSession("other", SessionDestination.Panel PanelKind.Settings)) dock

                let restored, _ = act ClientAction.Escape visited
                Expect.equal restored.panel.Value.scope dock.panel.Value.scope "restored scope"
                let preview, _ = pick (ChoicePickerAction.Select "dark") restored
                Expect.equal (ClientState.displayedTheme preview) ClientTheme.Dark "restored picker previews"

                pick (ChoicePickerAction.Confirm "dark") preview
                |> finishThemeSave ClientTheme.Dark
                |> ignore

            testCase "concurrent persisted theme edit preserves a Config avatar retry"
            <| fun () ->
                let state = ClientState.create "" "main"

                let prefs =
                    { state.preferences with
                        avatar =
                            Some
                                {
                                    Model = "saved.pmx"
                                    Display = AvatarDisplay.Auto
                                    Color = StageColor.Color
                                }
                    }

                let pending =
                    {
                        operation = "save"
                        target = state.selected
                        origin = PreferenceSaveOrigin.Config None
                        retryAvatar = true
                        queuedBackdropDim = None
                        preferences = prefs
                    }

                let saving =
                    { state with
                        preferences = prefs
                        preferencesPending = Some pending
                    }

                let merged = { prefs with theme = ClientTheme.Dark }

                let saved, effects =
                    ClientTransition.update 0L (ClientEvent.PreferencesSaved("save", Ok merged)) saving

                Expect.equal saved.preferences merged "merged settings retained"
                Expect.contains effects (ClientEffect.ApplyAvatar prefs.avatar) "retry uses this writer's edit"

            testCase "config cycles themes, serializes saves and never retries a disabled avatar for a theme edit"
            <| fun () ->
                let initial = ClientState.create "" "main"

                let mutable state =
                    { initial with
                        preferences =
                            { initial.preferences with
                                avatar =
                                    Some
                                        {
                                            Model = "/tmp/model.pmx"
                                            Display = AvatarDisplay.Auto
                                            Color = StageColor.Color
                                        }
                            }
                    }

                for expected in [ ClientTheme.Dark; ClientTheme.Light; ClientTheme.Auto ] do
                    let pending, effects =
                        ClientTransition.update 0L (ClientEvent.Act(ClientAction.StepSetting(FormField.Theme, 1))) state

                    let operation, saved =
                        effects
                        |> List.pick (function
                            | ClientEffect.SavePreferences(id, prefs) -> Some(id, prefs)
                            | _ -> None)

                    Expect.equal saved.theme expected "next theme"
                    Expect.equal pending.preferences.theme state.preferences.theme "wait for persistence"

                    let busy, extra =
                        ClientTransition.update
                            0L
                            (ClientEvent.Act(ClientAction.StepSetting(FormField.Theme, 1)))
                            pending

                    Expect.isEmpty extra "single pending save"

                    let committed, effects =
                        ClientTransition.update 0L (ClientEvent.PreferencesSaved(operation, Ok saved)) busy

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.ApplyAvatar _ -> true
                             | _ -> false))
                        "no renderer retry"

                    Expect.equal committed.preferences.theme expected "committed theme"
                    state <- committed

            testCase "theme is available in slash and omni across surfaces, including offline"
            <| fun () ->
                let landing = ClientState.create "" "main"

                let receive notification state =
                    ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

                let session =
                    landing
                    |> receive (ServerFrame.Event(HostEvent.Session(QueryResponseFixtures.snapshot "main")))

                let snapshot =
                    {
                        group_id = "g"
                        title = "Group"
                        members = []
                        archived = false
                        updated_at = 0L
                        latest_seq = 0L
                    }

                let group =
                    { session with
                        active = ActiveSurface.Group "g"
                    }
                    |> ClientRequests.registerSubscription (Request.Group("runtime", GroupRequest.Subscribe(Some "g")))
                    |> receive (ServerFrame.Reply("runtime", HostReply.Group(GroupReply.Subscribed(Some snapshot))))

                Expect.isSome group.activeGroup "group composer is active"

                for surface in [ landing; session; group ] do
                    for connected in [ true; false ] do
                        let state =
                            { surface with
                                connection =
                                    (if connected then
                                         ConnectionState.Connected
                                     else
                                         ConnectionState.Disconnected)
                            }

                        let typed, _ = act (ClientAction.TypeComposerText "/") state
                        let slash = CommandRegistry.slash typed |> Option.get |> CommandCompletion.matches
                        let omni, _ = act ClientAction.ToggleOmniPalette state

                        let commands =
                            OmniPalette.completion omni.interaction.omniPalette.Value omni
                            |> CommandCompletion.matches

                        for choices in [ slash; commands ] do
                            let item = choices |> List.find (fun choice -> choice.name = "theme")
                            Expect.equal item.action (ClientAction.OpenThemePicker None) "root command"
                            Expect.isNone item.disabledReason "available locally"

                        for alias in [ "palette"; "colors" ] do
                            let matches = CommandCompletion.ofQuery alias commands |> CommandCompletion.matches
                            Expect.equal matches.Head.action (ClientAction.OpenThemePicker None) alias

            testCase "theme slash arguments resolve, reject inline, and execute through the composer"
            <| fun () ->
                let initial = ClientState.create "" "main"

                for text, arg, reason in
                    [
                        "/theme", None, None
                        "/theme ", None, None
                        "/theme light", Some "light", None
                        "/theme bogus", Some "bogus", Some unknownTheme
                    ] do
                    let typed, _ = act (ClientAction.TypeComposerText text) initial

                    let choice =
                        CommandRegistry.slash typed
                        |> Option.bind CommandCompletion.selected
                        |> Option.get

                    Expect.equal choice.action (ClientAction.OpenThemePicker arg) text
                    Expect.equal choice.disabledReason reason text
                    let next, effects = act ClientAction.ComposerEnter typed

                    match arg, reason with
                    | None, _ -> Expect.equal (picker next).selected (Some "auto") "bare command opens theme picker"
                    | _, Some _ ->
                        Expect.equal (ClientState.composerEditor next).Text text "refusal retains the draft"
                        Expect.isEmpty effects "no save or chat submission"
                    | _ -> finishThemeSave ClientTheme.Light (next, effects) |> ignore

            testCase "standalone theme picker preserves the covered panel and serializes confirmation"
            <| fun () ->
                let config, _ =
                    ClientState.create "" "main" |> act (ClientAction.OpenPanel PanelKind.Settings)

                let omni, _ = act ClientAction.ToggleOmniPalette config
                let openTheme = ClientAction.OpenThemePicker None
                let dock, _ = act (ClientAction.AcceptOmni(Some openTheme)) omni
                Expect.equal dock.themePicker (Some dock.panel.Value.scope) "standalone scope"
                Expect.equal (picker dock).selected (Some "auto") "current theme highlighted"
                let same, effects = act openTheme dock
                Expect.equal same.panelSequence dock.panelSequence "no second scope"
                Expect.equal same.coveredPanels.Length 1 "only Config is covered"
                Expect.isEmpty effects "duplicate open does no work"

                let unchanged, effects = pick (ChoicePickerAction.Confirm "auto") same
                Expect.equal unchanged.panel.Value.scope config.panel.Value.scope "restore Config"
                Expect.isNone unchanged.themePicker "scope pruned on unchanged confirmation"
                Expect.isEmpty effects "no redundant save"

                let pending, effects = pick (ChoicePickerAction.Confirm "light") same
                Expect.equal pending.panel.Value.scope config.panel.Value.scope "restore Config during save"

                Expect.equal
                    pending.preferencesPending.Value.origin
                    (PreferenceSaveOrigin.Config None)
                    "shortcut is unscoped"

                Expect.isNone pending.themePicker "scope pruned before save completes"
                let reopened, _ = act openTheme pending
                Expect.equal (picker reopened).selected (Some "light") "reopening highlights pending theme"

                for key in [ "auto"; "dark" ] do
                    let busy, extra = pick (ChoicePickerAction.Confirm key) reopened
                    Expect.equal busy.panel.Value.scope reopened.panel.Value.scope "retry stays in same picker"

                    Expect.equal
                        busy.panel.Value.notice
                        (Some(PanelNotice.Attention "Choice not applied. Retry after the current save."))
                        "visible retry"

                    Expect.isEmpty extra "one writer"

                let cancelled, extra = pick ChoicePickerAction.Cancel reopened
                Expect.isEmpty extra "cancelling while busy emits no effects"
                Expect.isNone cancelled.themePicker "scope pruned on cancel"
                finishThemeSave ClientTheme.Light (cancelled, effects) |> ignore

            testCase "reopening a covered standalone picker preserves Config without leaving an orphaned picker"
            <| fun () ->
                let standalone, _ =
                    ClientState.create "" "main" |> act (ClientAction.OpenThemePicker None)

                let config, _ = act (ClientAction.OpenPanel PanelKind.Settings) standalone
                let reopened, _ = act (ClientAction.OpenThemePicker None) config
                Expect.notEqual reopened.themePicker standalone.themePicker "fresh standalone scope"
                let restored, effects = pick ChoicePickerAction.Cancel reopened
                Expect.equal restored.panel.Value.scope config.panel.Value.scope "return to the covering panel"
                Expect.isNone restored.themePicker "replacement picker closed"
                Expect.isEmpty restored.coveredPanels "closing Config will return to the composer"
                Expect.isEmpty effects "no save"

            testCase "confirming Config Theme dismisses the covered slash picker"
            <| fun () ->
                let initial = ClientState.create "" "main"
                let typed, _ = act (ClientAction.TypeComposerText "/theme") initial
                let standalone, _ = act ClientAction.ComposerEnter typed
                Expect.equal (picker standalone).selected (Some "auto") "slash picker starts at Auto"
                let omni, _ = act ClientAction.ToggleOmniPalette standalone

                let config, _ =
                    act (ClientAction.AcceptOmni(Some(ClientAction.OpenPanel PanelKind.Settings))) omni

                let nested, _ = act (ClientAction.OpenSettingChoice FormField.Theme) config

                let saved =
                    pick (ChoicePickerAction.Confirm "light") nested
                    |> finishThemeSave ClientTheme.Light

                Expect.equal saved.panel.Value.scope config.panel.Value.scope "confirmation returns to Config"
                let closed, _ = act ClientAction.Escape saved
                Expect.isNone closed.panel "Escape returns to the composer"
                Expect.isNone closed.themePicker "old preview removed"
                Expect.equal (ClientState.displayedTheme closed) ClientTheme.Light "Light remains visible"

            testCase "a Config choice belongs to the exact covered Settings panel"
            <| fun () ->
                let config, _ =
                    ClientState.create "" "main" |> act (ClientAction.OpenPanel PanelKind.Settings)

                let nested, _ = act (ClientAction.OpenSettingChoice FormField.Theme) config
                let parent, focus = List.exactlyOne nested.coveredPanels

                let replacement =
                    { parent with
                        scope = PanelId(nested.panelSequence + 1L)
                    }

                let orphan =
                    { nested with
                        panelStack = PanelStack.create nested.panel [ replacement, focus ]
                    }

                let rejected, effects = pick (ChoicePickerAction.Confirm "light") orphan

                Expect.isEmpty effects "a different Settings instance cannot receive the choice"
                Expect.equal rejected.panel.Value.scope nested.panel.Value.scope "rejection stays in the picker"

                Expect.equal
                    rejected.panel.Value.notice
                    (Some(PanelNotice.Attention "This setting is no longer available."))
                    "the stale destination is reported"

            testCase "direct theme arguments normalize, validate and respect the pending writer"
            <| fun () ->
                let state = ClientState.create "" "main"

                let direct raw =
                    act (ClientAction.OpenThemePicker(Some raw))

                let invalid, effects = direct "unknown" state
                Expect.equal invalid.notice (Some unknownTheme) "validation notice"
                Expect.isEmpty effects "invalid input is local"
                let unchanged, effects = direct "auto" invalid
                Expect.equal unchanged.notice (Some "Theme is already Auto.") "unchanged confirmation clears validation"
                Expect.isEmpty effects "unchanged theme does not write"
                let pending, effects = direct " LiGhT " unchanged
                let busy, extra = direct "dark" pending
                Expect.equal busy.preferencesPending pending.preferencesPending "first save stays in flight"
                Expect.equal busy.feedback.transient (Some "Saving preferences…") "progress feedback"
                Expect.isEmpty extra "no second write"
                finishThemeSave ClientTheme.Light (busy, effects) |> ignore

            testCaseTask "standalone and Config theme pickers preview each frame and Escape restores the palette"
            <| fun () ->
                withStage (fun stage ->
                    let state = ClientState.create "" "main"
                    stage.ConfigureTerminal(caps TrueColor None)

                    let frame state =
                        let palette, _, _, _ = stage.PrepareFrame state

                        Expect.isFalse
                            (stage.BeforeFrame(state, DirectorInput.project state))
                            "preparing layout already resolved the frame's palette"

                        palette

                    let config, _ = act (ClientAction.OpenPanel PanelKind.Settings) state
                    let standalone, _ = act (ClientAction.OpenThemePicker None) state
                    let nested, _ = act (ClientAction.OpenSettingChoice FormField.Theme) config

                    let appearance state =
                        let choice = picker state
                        choice.title, choice.options, choice.selected, choice.colorEffortLevels

                    Expect.equal (appearance nested) (appearance standalone) "both entries present the same picker"
                    Expect.equal (picker standalone).destination ChoiceDestination.ThemeShortcut "shortcut destination"

                    Expect.equal
                        (picker nested).destination
                        (ChoiceDestination.Settings(config.panel.Value.scope, FormField.Theme))
                        "Settings field destination"

                    use fixture = new CompanionPackFixture.PackFixture()
                    let pack = stagePack fixture

                    for dock in [ standalone; nested ] do
                        let preview, effects = pick (ChoicePickerAction.Select "dark") dock
                        Expect.isEmpty effects "navigation emits no write"
                        Expect.equal preview.preferences state.preferences "saved preferences are unchanged"
                        Expect.equal (ClientState.displayedTheme preview) ClientTheme.Dark "live theme"
                        Expect.equal (frame preview) (palette ClientTheme.Dark) "live frame"

                        Expect.isTrue
                            (obj.ReferenceEquals(frame preview, frame preview))
                            "layout and draw reuse the palette"

                        let capabilities = caps TrueColor None
                        stage.ConfigureTerminal capabilities

                        let setup, _ =
                            let local, wizard = previewWizard pack ClientTheme.Light

                            let preview =
                                { preview with
                                    preferences = local.preferences
                                    companionPacks = local.companionPacks
                                }
                                |> PanelRouter.openPanel (PanelPage.Setup wizard)

                            stage.BeforeFrame(preview, DirectorInput.project preview) |> ignore
                            stage.PrepareSetup(ignore, preview.panel.Value.keyScope, preview, wizard)

                        Expect.equal
                            setup.Background
                            (palette ClientTheme.Light).Background
                            "hidden picker cannot override Setup"

                        let fromOmni, _ = act ClientAction.ToggleOmniPalette preview

                        let same, _ =
                            act (ClientAction.AcceptOmni(Some(ClientAction.OpenThemePicker None))) fromOmni

                        Expect.equal same.panel.Value.scope dock.panel.Value.scope "Omni keeps active Theme picker"
                        Expect.equal same.coveredPanels.Length dock.coveredPanels.Length "no extra stack entry"
                        let cancelled, effects = act ClientAction.Escape preview
                        Expect.isEmpty effects "Escape emits no write"
                        Expect.isNone cancelled.themePicker "standalone scope pruned"

                        Expect.equal
                            (cancelled.panel |> Option.map _.scope)
                            (dock.coveredPanels |> List.tryHead |> Option.map (fst >> _.scope))
                            "return to origin"

                        Expect.equal (ClientState.displayedTheme cancelled) ClientTheme.Auto "preview cleared"
                        Expect.equal (frame cancelled) (palette ClientTheme.Auto) "frame restored immediately"

                    let reported = caps TrueColor (Some(240uy, 240uy, 240uy))
                    stage.ConfigureTerminal reported

                    Expect.isTrue
                        (stage.BeforeFrame(state, DirectorInput.project state))
                        "a changed palette invalidates a frame without prior layout preparation"

                    Expect.equal (frame state) (TerminalTheme.resolve ClientTheme.Auto reported) "OSC 11 palette")

            testCase "presets own rich-color canvases independently of OSC reports and preserve ANSI fallback"
            <| fun () ->
                for theme, stage in
                    [
                        ClientTheme.Dark, Rgb(26uy, 31uy, 36uy)
                        ClientTheme.Light, Rgb(245uy, 240uy, 226uy)
                    ] do
                    for depth in [ TrueColor; Palette256 ] do
                        for background in [ None; Some(0uy, 0uy, 0uy); Some(255uy, 255uy, 255uy) ] do
                            let capabilities =
                                { caps depth background with
                                    Foreground = Some(255uy, 0uy, 0uy)
                                }

                            let actual = TerminalTheme.resolve theme capabilities
                            Expect.equal actual.Background stage "preset canvas"
                            Expect.equal actual.RecessedWell stage "stage canvas"
                            Expect.equal actual.Foreground (palette theme).Foreground "OSC 10 cannot change preset ink"

                    for background in [ None; Some(255uy, 255uy, 255uy) ] do
                        let capabilities = caps Palette16 background

                        Expect.equal
                            (TerminalTheme.resolve theme capabilities)
                            (TerminalTheme.resolve ClientTheme.Auto capabilities)
                            "native ANSI roles"

                for background in [ None; Some(255uy, 255uy, 255uy); Some(0uy, 0uy, 0uy) ] do
                    Expect.equal
                        (TerminalTheme.resolve ClientTheme.Auto (caps TrueColor background)).Background
                        Default
                        "Auto canvas"

                let light =
                    TerminalTheme.resolve ClientTheme.Auto (caps TrueColor (Some(245uy, 240uy, 226uy)))

                Expect.equal light.Foreground (Rgb(27uy, 40uy, 46uy)) "neutral Auto ink"

            testCase "primary text and local fills are readable before and after 256-color output"
            <| fun () ->
                for depth in [ TrueColor; Palette256 ] do
                    let palettes =
                        [
                            for theme in List.tail ClientTheme.ordered do
                                let p = TerminalTheme.resolve theme (caps depth None)
                                p, p.Background
                            for gray in [ 0uy; 100uy; 116uy; 117uy; 118uy; 119uy; 128uy; 150uy; 255uy ] do
                                let native = (gray, gray, gray)
                                TerminalTheme.resolve ClientTheme.Auto (caps depth (Some native)), Rgb(gray, gray, gray)
                        ]

                    for p, canvas in palettes do
                        for convert in (if depth = Palette256 then [ id; quantized ] else [ id ]) do
                            Expect.isGreaterThanOrEqual
                                (TerminalTheme.contrast (convert p.Foreground) canvas)
                                4.5
                                "foreground on the base canvas"

                        for surface in [ p.RecessedWell; p.Surface ] do
                            readable depth p.Foreground surface

                        readable depth p.SelectedText p.Selection
                        readable depth p.Added p.AddedBackground
                        readable depth p.Removed p.RemovedBackground
                        readable depth p.MatchHighlight p.FindMatchBackground
                        readable depth p.MatchHighlight p.FindHighlightBackground

                        let selected = (TerminalTheme.theme p).ListSelected
                        readable depth selected.Foreground selected.Background

            testCase "Miku themes preserve authored foregrounds on canvas and backdrop"
            <| fun () ->
                let authored (palette: TerminalPalette) =
                    [
                        palette.Foreground
                        palette.Placeholder
                        palette.Accent
                        palette.SecondaryAccent
                        palette.AlertCaution
                        palette.AlertNote
                        palette.AlertTip
                        palette.Attention
                        palette.GroupColors[4]
                    ]

                for theme, data in [ ClientTheme.Dark, BuiltInThemes.dark; ClientTheme.Light, BuiltInThemes.light ] do
                    let expected =
                        [
                            data.colors["editor.foreground"].color
                            data.colors["input.placeholderForeground"].color
                            data.scopes["keyword.control"].color
                            data.colors["editorCursor.foreground"].color
                            data.colors["markdownAlert.caution.foreground"].color
                            data.colors["markdownAlert.note.foreground"].color
                            data.colors["markdownAlert.tip.foreground"].color
                            data.colors["editorWarning.foreground"].color
                            data.colors["scmGraph.foreground5"].color
                        ]

                    let resolved = TerminalTheme.resolveWith Map.empty theme (caps TrueColor None)

                    for palette in [ resolved; TerminalTheme.overBackdrop resolved ] do
                        Expect.equal (authored palette) expected "authored foreground roles"

            testCase "custom VS Code theme foregrounds survive bright overlays and a transparent backdrop"
            <| fun () ->
                withThemes (fun root ->
                    File.WriteAllText(
                        Path.Combine(root, "custom.json"),
                        """{
                            "type": "dark",
                            "colors": {
                                "editor.background": "#0D1117",
                                "editor.foreground": "#8B949E",
                                "list.hoverBackground": "#FFFFFF",
                                "editor.selectionBackground": "#FFFFFF",
                                "editor.findMatchBackground": "#FFFFFF",
                                "textLink.foreground": "#58A6FF",
                                "errorForeground": "#F85149"
                            },
                            "tokenColors": [{"scope": "keyword.control", "settings": {"foreground": "#BC8CFF"}}]
                        }"""
                    )

                    let themes, warnings = VsCodeTheme.discover (Some root)
                    Expect.isEmpty warnings "custom theme loads"

                    let p =
                        TerminalTheme.resolveWith
                            (VsCodeTheme.catalog themes)
                            (ClientTheme.Custom "custom")
                            (caps TrueColor None)

                    let expected =
                        [ "#8B949E"; "#58A6FF"; "#F85149"; "#BC8CFF" ]
                        |> List.map (VsCodeTheme.hex >> _.color)

                    for palette in [ p; TerminalTheme.overBackdrop p ] do
                        Expect.equal
                            [ palette.Foreground; palette.Link; palette.Error; palette.Keyword ]
                            expected
                            "authored foregrounds"

                    Expect.equal (TerminalTheme.overBackdrop p) (transparentBackdrop p) "only chrome changes")

            testCase "all reasoning efforts use distinct Miku and ANSI styles"
            <| fun () ->
                let efforts =
                    [ "none"; "minimal"; "low"; "medium"; "high"; "xhigh"; "max"; "ultra" ]

                for p in
                    [
                        palette ClientTheme.Dark
                        palette ClientTheme.Light
                        palette ClientTheme.Auto
                    ] do
                    let styles = efforts |> List.map (TerminalTheme.reasoningEffortStyle p)

                    Expect.hasLength (List.distinct styles) efforts.Length "every effort is distinct"
                    Expect.all styles (fun style -> style.Foreground <> p.Foreground) "every effort uses semantic ink"

                    Expect.all
                        styles
                        (fun style -> style.Attributes &&& TextAttributes.Dim = TextAttributes.None)
                        "palette colors avoid dim text"

                    Expect.equal
                        (TerminalTheme.reasoningEffortStyle { p with GroupColors = [||] } "xhigh")
                        (Style.foreground p.Attention |> Style.withAttributes TextAttributes.Bold)
                        "extra-high falls back to bold attention"

                let ansi = palette ClientTheme.Auto
                let none = TerminalTheme.reasoningEffortStyle ansi "none"
                Expect.equal none.Foreground ansi.Placeholder "ANSI none uses the fallback placeholder"

                let noInk =
                    TerminalTheme.reasoningEffortStyle
                        { ansi with
                            Placeholder = Color.Default
                        }
                        "none"

                Expect.equal noInk.Attributes TextAttributes.Dim "the default foreground uses terminal dim"

            testCaseTask "stage palettes keep authored colors over transparent backdrops and preserve setup handoff"
            <| fun () ->
                withStage (fun stage ->
                    let avatarOptions =
                        {
                            Model = "unused.pmx"
                            Display = AvatarDisplay.Auto
                            Color = StageColor.Color
                        }

                    use fixture = new CompanionPackFixture.PackFixture()
                    let pack = stagePack fixture

                    for theme in ClientTheme.ordered do
                        for depth in [ TrueColor; Palette256; Palette16 ] do
                            for background in [ None; Some(16uy, 24uy, 32uy); Some(245uy, 240uy, 226uy) ] do
                                let preview, wizard = previewWizard pack theme
                                let initial = ClientState.create "" "main"

                                let workspace =
                                    { initial with
                                        preferences =
                                            { preview.preferences with
                                                avatar = Some avatarOptions
                                            }
                                        interaction =
                                            { initial.interaction with
                                                avatar = Some(AvatarInteraction.initial)
                                            }
                                    }

                                let capabilities = caps depth background
                                stage.ConfigureTerminal capabilities
                                let original = TerminalTheme.resolve theme capabilities
                                let setupState = preview |> PanelRouter.openPanel (PanelPage.Setup wizard)
                                stage.BeforeFrame(setupState, DirectorInput.project setupState) |> ignore

                                let setup, _ =
                                    stage.PrepareSetup(ignore, setupState.panel.Value.keyScope, setupState, wizard)

                                stage.BeforeFrame(workspace, DirectorInput.project workspace) |> ignore
                                let frame, _, _, _ = stage.PrepareFrame workspace

                                Expect.equal
                                    (TerminalTheme.stageColors setup)
                                    (TerminalTheme.stageColors frame)
                                    "warm handoff stage colors"

                                Expect.equal setup.Background original.Background "setup restores explicit canvas"
                                Expect.equal frame.Background Default "workspace backdrop is transparent"

                                if original.RecessedWell <> Default then
                                    Expect.equal
                                        frame
                                        (transparentBackdrop original)
                                        "only chrome changes on explicit and OSC backdrops"

                                let inactive =
                                    { workspace with
                                        interaction =
                                            { workspace.interaction with
                                                avatar = None
                                            }
                                    }

                                stage.BeforeFrame(inactive, DirectorInput.project inactive) |> ignore
                                let inactivePalette, _, _, _ = stage.PrepareFrame inactive
                                Expect.equal inactivePalette original "no backdrop leaves palette unchanged")

            testCase "colored OSC canvases remain readable when xterm rounding crosses the luminance boundary"
            <| fun () ->
                for r, g, b in
                    [
                        (192uy, 112uy, 0uy)
                        (192uy, 96uy, 0uy)
                        (192uy, 64uy, 160uy)
                        (192uy, 64uy, 128uy)
                    ] do
                    let p = TerminalTheme.resolve ClientTheme.Auto (caps Palette256 (Some(r, g, b)))

                    for convert in [ id; quantized ] do
                        Expect.isGreaterThanOrEqual
                            (TerminalTheme.contrast (convert p.Foreground) (Rgb(r, g, b)))
                            4.5
                            "OSC canvas itself is never quantized"

                    readable p.ColorDepth p.Added p.AddedBackground
                    readable p.ColorDepth p.Removed p.RemovedBackground

            testCase "selection always keeps one tint, hyperlink and emphasis even for low-contrast ink"
            <| fun () ->
                for depth in [ TrueColor; Palette256 ] do
                    for theme in List.tail ClientTheme.ordered do
                        let p = TerminalTheme.resolve theme (caps depth None)

                        for foreground in [ Default; p.SelectionTint; p.Keyword; p.Comment; p.Added; p.Removed ] do
                            let original =
                                { Style.Default with
                                    Foreground = foreground
                                    Link = "https://example.org"
                                    Attributes =
                                        TextAttributes.Reverse ||| TextAttributes.Underline ||| TextAttributes.Bold
                                }

                            let selected = TerminalTheme.selectionStyle p original
                            Expect.equal selected.Background p.SelectionTint "uniform background"
                            Expect.equal selected.Link original.Link "OSC 8 preserved"

                            Expect.equal
                                selected.Attributes
                                (TextAttributes.Underline ||| TextAttributes.Bold)
                                "only Reverse removed"

                            readable p.ColorDepth selected.Foreground selected.Background

                let ansi = TerminalTheme.selectionStyle (palette ClientTheme.Auto) Style.Default

                Expect.isTrue
                    ((ansi.Attributes &&& TextAttributes.Reverse = TextAttributes.Reverse))
                    "native reverse fallback"

            testCase "focused button text stays readable on custom selection tints at both rich color depths"
            <| fun () ->
                withThemes (fun root ->
                    for tint in [ "#0078c8"; "#777777" ] do
                        let json =
                            sprintf
                                """{"colors":{"editor.background":"#fff","editor.selectionBackground":"%s","button.background":"#000","button.foreground":"#fff"}}"""
                                tint

                        File.WriteAllText(Path.Combine(root, "custom.json"), json)
                        let found, warnings = VsCodeTheme.discover (Some root)
                        Expect.isEmpty warnings "valid custom theme"

                        for depth in [ TrueColor; Palette256 ] do
                            let p =
                                TerminalTheme.resolveWith
                                    (VsCodeTheme.catalog found)
                                    (ClientTheme.Custom "custom")
                                    (caps depth None)

                            let selected = TerminalTheme.selectionStyle p (TerminalTheme.theme p).Selected
                            Expect.equal selected.Background (VsCodeTheme.hex tint).color "configured tint retained"
                            readable p.ColorDepth selected.Foreground selected.Background)

            testCase "unattainable selection contrast falls back to the stronger ink"
            <| fun () ->
                let tint = Rgb(0uy, 116uy, 200uy)

                let p =
                    { palette ClientTheme.Dark with
                        SelectionTint = tint
                        ColorDepth = Palette256
                    }

                let black, white = Rgb(0uy, 0uy, 0uy), Rgb(255uy, 255uy, 255uy)

                let worst ink =
                    min (TerminalTheme.contrast ink tint) (TerminalTheme.contrast ink (quantized tint))

                Expect.isLessThan (worst black) 4.5 "black misses the true-color threshold"
                Expect.isLessThan (worst white) (worst black) "white scores lower after rounding"
                let selected = TerminalTheme.selectionStyle p (Style.foreground white)
                Expect.equal selected.Foreground black "strongest minimum contrast"
                Expect.equal selected.Background tint "requested selection color retained"

                let trueColor = { p with ColorDepth = TrueColor }
                let selected = TerminalTheme.selectionStyle trueColor (Style.foreground white)
                Expect.equal selected.Foreground white "TrueColor preserves ink that only fails after quantization"
                readable TrueColor selected.Foreground selected.Background

            testCase "lexical roles preserve UTF-16 positions and reject lookalikes"
            <| fun () ->
                let check lang text (fragment: string) expected =
                    let language = CodeHighlight.language lang |> Option.get
                    let tokens, _ = CodeHighlight.line language CodeHighlight.Normal text
                    Expect.equal tokens.Length text.Length "one token per UTF-16 code unit"
                    let offset = text.IndexOf(fragment, StringComparison.Ordinal)
                    Expect.isGreaterThanOrEqual offset 0 "fixture fragment exists"

                    Expect.all
                        tokens[offset .. offset + fragment.Length - 1]
                        ((=) expected)
                        (sprintf "%s: %s" lang fragment)

                for lang, text, fragment, kind in
                    [
                        "python", "@cached", "@cached", TokenKind.Macro
                        "ts", "@sealed", "@sealed", TokenKind.Macro
                        "rust", "println!(msg)", "println!", TokenKind.Macro
                        "rust", "if a!=b {}", "a", TokenKind.Plain
                        "rust", "if a!=b {}", "!=", TokenKind.Operator
                        "javascript", "  /foo/.test(x)", "/foo/", TokenKind.Regex
                        "javascript", "  x / y", "/", TokenKind.Operator
                        "css", "a:hover { color: red; }", "a", TokenKind.TypeName
                        "css", "a:hover { color: red; }", "hover", TokenKind.TypeName
                        "css", "a:hover { color: red; }", "color", TokenKind.Property
                        "css", "a:hover { color: red; }", "red", TokenKind.Literal
                        "css", "p::before {", "p", TokenKind.TypeName
                        "css", "p::before {", "before", TokenKind.TypeName
                        "css", "div:nth-child(2)", "nth-child", TokenKind.TypeName
                        "css", "background-color: #fff;", "background-color", TokenKind.Property
                        "css", "background-color: #fff;", "#fff", TokenKind.Regex
                        "css", "{color:red}", "color", TokenKind.Property
                        "css", "{color:red}", "red", TokenKind.Literal
                        "css", "color:red;", "color", TokenKind.Property
                        "css", """{content:"{"}""", "content", TokenKind.Property
                        "css", "/* text */ color:red;", "color", TokenKind.Property
                        "rust", "unsafe fn run()", "unsafe", TokenKind.Removed
                        "yaml", "name: &anchor", "&anchor", TokenKind.Macro
                        "yaml", "copy: *alias", "*alias", TokenKind.Macro
                        "toml", " [[array.table]] # header", "[[array.table]]", TokenKind.Section
                        "ini", " [section]", "[section]", TokenKind.Section
                        "sh", "echo ${HOME}", "${HOME}", TokenKind.Variable
                        "ps1", "echo $Value", "$Value", TokenKind.Variable
                        "scss", "$item: 1rem", "$item", TokenKind.Variable
                        "css", "--custom: 1rem", "--custom", TokenKind.Variable
                        "less", ".box { color: #aabbcc; }", "#aabbcc", TokenKind.Regex
                        "sass", "color: red", "color", TokenKind.Property
                        "css", ".foo {padding: 2rem}", "2rem", TokenKind.Number
                        "javascript", "const re = /a[b/]/gi;", "/a[b/]/gi", TokenKind.Regex
                        "python", "cls.run(self)", "cls", TokenKind.Keyword
                        "python", "cls.run(self)", "self", TokenKind.Keyword
                        "md", "## Hello", "##", TokenKind.MdHeadingPunctuation
                        "markdown", "## Hello", "Hello", TokenKind.MdHeading
                        "md", "> cited", "cited", TokenKind.MdQuote
                        "md", "2. item", "2. ", TokenKind.MdList
                        "md", "* item", "* ", TokenKind.MdList
                        "md", "a `code`", "`code`", TokenKind.MdCode
                        "md", "[name](url)", "[name](url)", TokenKind.MdLink
                        "md", "**strong**", "**", TokenKind.Operator
                        "javascript", "const value = true;", "true", TokenKind.Constant
                        "python", "value = None", "None", TokenKind.Constant
                        "python", "Trueish = False", "Trueish", TokenKind.TypeName
                        "json", "{\"key\": false}", "\"key\"", TokenKind.Property
                        "json", "{\"key\": false}", "false", TokenKind.Constant
                        "yaml", "  - long-key: true", "long-key", TokenKind.Property
                        "yaml", "  key: true", "key", TokenKind.Property
                        "yaml", "{a: 1, b: 2}", "a", TokenKind.Property
                        "yaml", "{a: 1, b: 2}", "b", TokenKind.Property
                        "yaml", "url: https://example.org", "url", TokenKind.Property
                        "yaml", "url: https://example.org", "https", TokenKind.Plain
                        "toml", "a.b = 1", "a", TokenKind.Property
                        "toml", "a.b = 1", "b", TokenKind.Property
                        "ini", "  key: value", "key", TokenKind.TypeName
                        "ini", "other key: value", "key", TokenKind.Plain
                        "toml", "some-key = true", "some-key", TokenKind.Property
                        "toml", "\"quoted\" = false", "\"quoted\"", TokenKind.Property
                        "html", "<div data-id='hello'>name=value</div>", "data-id", TokenKind.Property
                        "html", "<div data-id='hello'>name=value</div>", "'hello'", TokenKind.Literal
                        "html", "<div>name=value</div>", "name", TokenKind.Plain
                        "fsharp", "let x = a + b", "+", TokenKind.Operator
                        "javascript", "call({ x: 1 });", "{", TokenKind.Punctuation
                        "javascript", "// true + key:", "true", TokenKind.Comment
                        "python", "'None + 🐱'", "🐱", TokenKind.Literal
                        "diff", "+++counter", "+++counter", TokenKind.Added
                        "diff", "---counter", "---counter", TokenKind.Removed
                        "diff", "+++ b/file.fs", "+++ b/file.fs", TokenKind.Meta
                    ] do
                    check lang text fragment kind

            testCase "large data lines retain exact tokens with bounded allocations"
            <| fun () ->
                let repeated count prefix segment suffix =
                    prefix + String.replicate count segment + suffix

                for name, text, expected in
                    [
                        "json",
                        repeated 16000 "[" "0," "0]",
                        (fun i ->
                            if i % 2 = 1 then
                                TokenKind.Number
                            else
                                TokenKind.Punctuation)
                        "yaml",
                        repeated 4000 "{" "a: 0, " "a: 0}",
                        (fun i ->
                            if i = 0 then
                                TokenKind.Punctuation
                            else
                                match (i - 1) % 6 with
                                | 0 -> TokenKind.Property
                                | 1
                                | 4 -> TokenKind.Punctuation
                                | 3 -> TokenKind.Number
                                | _ -> TokenKind.Plain)
                        "toml",
                        repeated 16000 "" "a." "a = 1",
                        (fun i ->
                            if i < 32001 then
                                (if i % 2 = 0 then
                                     TokenKind.Property
                                 else
                                     TokenKind.Punctuation)
                            elif i = 32002 then
                                TokenKind.Operator
                            elif i = 32004 then
                                TokenKind.Number
                            else
                                TokenKind.Plain)
                        "ini",
                        repeated 8000 "" "a: " "a: 0",
                        (fun i ->
                            if i = 0 then TokenKind.TypeName
                            elif i = 24003 then TokenKind.Number
                            elif i % 3 = 0 then TokenKind.Plain
                            elif i % 3 = 1 then TokenKind.Punctuation
                            else TokenKind.Plain)
                    ] do
                    let language = CodeHighlight.language name |> Option.get
                    CodeHighlight.line language CodeHighlight.Normal "warmup: 0" |> ignore
                    let before = GC.GetAllocatedBytesForCurrentThread()
                    let tokens, state = CodeHighlight.line language CodeHighlight.Normal text
                    let allocated = GC.GetAllocatedBytesForCurrentThread() - before
                    Expect.isLessThan allocated (16L * 1024L * 1024L) (sprintf "%s allocated %d bytes" name allocated)
                    Expect.equal tokens.Length text.Length "one token per UTF-16 code unit"
                    Expect.equal state CodeHighlight.Normal "line completed"

                    for i in 0 .. tokens.Length - 1 do
                        Expect.equal tokens[i] (expected i) (sprintf "%s offset %d" name i)

            testCaseTask "partial companion previews paint both wizard layouts without flattening the nameplate"
            <| fun () ->
                task {
                    use fixture = new CompanionPackFixture.PackFixture()
                    let pack = stagePack fixture

                    for theme in [ ClientTheme.Dark; ClientTheme.Light ] do
                        let p = palette theme
                        let preview, wizard = previewWizard pack theme

                        for columns, rows in [ 80, 24; 100, 30; 50, 30 ] do
                            let layout = SetupWizardView.layout columns rows true
                            let width, height = SetupWizardView.viewport columns rows layout |> Option.get
                            let stageX = columns - width
                            let companionColor = Rgb(73uy, 137uy, 191uy)

                            let backdrop =
                                Ui.empty |> Ui.paint (Style.Default |> Style.withBackground companionColor)

                            let stage = SetupWizardView.stage p width height pack backdrop

                            let screen =
                                SetupWizardView.renderWithGallery
                                    id
                                    (fun _ _ _ _ -> None)
                                    preview.setupData
                                    p
                                    ignore
                                    wizard
                                    columns
                                    rows
                                    layout
                                    (Some stage)

                            let buffer = draw columns rows p (screen |> TerminalTheme.canvas false p)
                            Expect.isTrue buffer.HasBackdrop "stage captured the partial backdrop"

                            for y in 0 .. rows - 1 do
                                for x in 0 .. columns - 1 do
                                    Expect.notEqual buffer[x, y].Style.Background Default "no native canvas holes"

                                    if x < stageX || y >= height then
                                        Expect.contains
                                            [ p.Background; p.Surface; p.SelectionTint ]
                                            buffer[x, y].Style.Background
                                            "form and margins retain theme surfaces after backdrop capture"

                            let titleRow, titleColumn =
                                [ 0 .. rows - 1 ]
                                |> List.pick (fun y ->
                                    let x = (buffer.RowText y).IndexOf("Galatea", StringComparison.Ordinal)
                                    if x >= 0 then Some(y, x) else None)

                            Expect.equal
                                buffer[titleColumn, titleRow].Style.Background
                                p.Background
                                "form card keeps its canvas even when the portrait stage captures first"

                            for x in stageX .. stageX + TextWidth.measure " ◇ Preview " - 1 do
                                Expect.equal
                                    buffer[x, height - 1].Style.Background
                                    (ColorPalette.blend companionColor p.Scrim 0.65)
                                    "nameplate preserves dimmed companion cells"

                            Expect.equal
                                buffer[stageX + 1, height - 1].Style.Foreground
                                (TerminalTheme.overBackdrop p).Foreground
                                "nameplate uses backdrop ink"

                            use companion = new CompanionView(ignore)
                            Expect.isSome (SetupWizard.preview preview.setupData wizard) "runner has an active preview"

                            let runner =
                                SetupWizardRunner.view id columns rows p companion ignore preview.setupData wizard

                            let buffer = draw columns rows p runner

                            for y in 0 .. rows - 1 do
                                for x in 0 .. columns - 1 do
                                    Expect.notEqual
                                        buffer[x, y].Style.Background
                                        Default
                                        "runner paints full canvas with a partial preview"
                }

            testCase "explicit canvases cover landing, tiny view, empty transcript and custom trays"
            <| fun () ->
                for theme in [ ClientTheme.Dark; ClientTheme.Light ] do
                    let p = palette theme
                    let state = ClientState.create "" "main"

                    let render width height snapshot =
                        ClientPresentationFixture.renderView
                            {
                                columns = width
                                lines = height
                                palette = p
                                terminalLink = None
                                pulse = 0
                                dispatch = ignore
                                nextCompanionCharacter = None
                                renderAvatar = None
                            }
                            snapshot
                        |> draw width height p

                    let check (buffer: CellBuffer) =
                        for y in 0 .. buffer.Height - 1 do
                            for x in 0 .. buffer.Width - 1 do
                                Expect.notEqual
                                    buffer[x, y].Style.Background
                                    Default
                                    (sprintf "canvas hole at %d,%d" x y)

                    check (render 80 24 state)
                    check (render 12 3 state)

                    let omni, _ =
                        ClientTransition.update 0L (ClientEvent.Act ClientAction.ToggleOmniPalette) state

                    check (render 80 24 omni)

                    check (
                        draw
                            80
                            24
                            p
                            (TerminalTheme.canvas
                                false
                                p
                                (ConversationView.elementFromSnapshot "empty" p (TranscriptState()) ignore ignore))
                    )

                    check (
                        draw
                            80
                            6
                            p
                            (ComposerTray.historyView p None 80 6 state ignore
                             |> TerminalTheme.canvas false p)
                    )
            testCaseTask "setup wizard paints the explicit canvas without a companion"
            <| fun () ->
                task {
                    for theme in [ ClientTheme.Dark; ClientTheme.Light ] do
                        let p = palette theme
                        let state = ClientState.create "" "main"
                        use companion = new CompanionView(ignore)

                        let wizard, _ =
                            SetupWizard.start
                                { state.setupData with
                                    preferences = { state.preferences with theme = theme }
                                }

                        let buffer =
                            draw 80 24 p (SetupWizardRunner.view id 80 24 p companion ignore state.setupData wizard)

                        for y in 0..23 do
                            for x in 0..79 do
                                Expect.notEqual buffer[x, y].Style.Background Default "setup canvas has no native holes"
                }

            testCase "Markdown decorations retain source spans and use the themed rails and checkpoint"
            <| fun () ->
                let p = palette ClientTheme.Dark

                let text =
                    "- one\n* two\n+ three\n\n1. ordered\n\n2) alternate\n\n> > nested\n\n| A | B |\n|---|---|\n| C | D |"

                let compacted =
                    { entry "summary" with
                        id = "checkpoint"
                        kind = TranscriptKind.Compacted
                        summary = TranscriptSummary.plain "Context compacted"
                    }

                let reader = TranscriptState().SetEntries([ entry text; compacted ]).Layout(60, 32)

                let buffer =
                    ConversationView.elementFromSnapshot "body" p reader ignore ignore
                    |> draw 60 32 p

                let observations =
                    [
                        for y, row in Array.indexed reader.VisibleRows do
                            for i, cell in Array.indexed row.cells do
                                yield row, cell, buffer[row.CellColumn i, y].Style.Foreground
                    ]

                for marker in [ "-"; "*"; "+"; "1"; "2" ] do
                    let _, cell, color =
                        observations
                        |> List.find (fun (_, cell, _) -> cell.role = CellRole.ListMarker && cell.text = marker)

                    Expect.equal color p.ListMarker "marker color"

                    Expect.equal
                        (text.Substring(cell.sourceStart, cell.sourceEnd - cell.sourceStart))
                        marker
                        "source slice"

                    Expect.equal cell.copyText marker "copy text"

                for depth in 0..1 do
                    let _, _, color =
                        observations
                        |> List.find (fun (_, cell, _) -> cell.role = CellRole.QuoteRail depth && cell.text = "▎")

                    Expect.equal color p.IndentGuides[depth] "nested rail"

                for style in [ Table; TableHeader; TableDivider ] do
                    let _, _, color =
                        observations
                        |> List.find (fun (row, cell, _) ->
                            row.style = style
                            && (style = TableDivider || cell.role = CellRole.TableSeparator))

                    Expect.equal color p.TableBorder "table structure"

                for glyph, expected in [ "─", p.CheckpointRule; "✦", p.Accent ] do
                    let _, _, color =
                        observations
                        |> List.find (fun (row, cell, _) -> row.kind = Compacted && cell.text = glyph)

                    Expect.equal color expected "checkpoint decoration"

            testCase "narrow nested quotes reserve two columns for a wide glyph"
            <| fun () ->
                let p = palette ClientTheme.Dark
                let reader = TranscriptState().SetEntries([ entry "> > > 界" ]).Layout(9, 8)

                let buffer =
                    ConversationView.elementFromSnapshot "body" p reader ignore ignore |> draw 9 8 p

                Expect.isTrue
                    ([ 0 .. buffer.Height - 1 ]
                     |> List.exists (fun y -> (buffer.RowText y).Contains "界"))
                    "quoted glyph visible"

            testCase "command and search hits retain their visible text and select distinct washes"
            <| fun () ->
                let p = palette ClientTheme.Dark

                let locate (buf: CellBuffer) (label: string) =
                    [ 0 .. buf.Height - 1 ]
                    |> List.pick (fun y ->
                        let x = (buf.RowText y).IndexOf(label, StringComparison.Ordinal)
                        if x < 0 then None else Some(x, y))

                let choice =
                    {
                        name = "theme"
                        description = "select"
                        disabledReason = None
                        action = ClientAction.OpenThemePicker None
                    }

                let completion = CommandCompletion.ofQuery "tm" [ choice ]

                for palette in [ p; TerminalTheme.overBackdrop p ] do
                    let buf =
                        CommandResults.canvas palette true 50 1 completion ignore ignore
                        |> draw 50 1 palette

                    let x, y = locate buf "/theme"

                    for i in 0..5 do
                        let expected =
                            if i = 1 || i = 4 then
                                palette.MatchHighlight
                            else
                                palette.SlashCommand

                        Expect.equal buf[x + i, y].Style.Foreground expected "fuzzy slash name"

                        Expect.equal
                            buf[x + i, y].Style.Background
                            palette.SlashCommandBackground
                            "active slash background"

                    let descriptionQuery = CommandCompletion.ofQuery "lect" [ choice ]

                    let omni =
                        CommandResults.canvas palette false 50 1 descriptionQuery ignore ignore
                        |> draw 50 1 palette

                    let dx, dy = locate omni "select"
                    Expect.equal omni[dx + 2, dy].Style.Foreground palette.MatchHighlight "description-only Omni match"

                    let entries =
                        [
                            for id in [ "a"; "b" ] ->
                                ClientConversations.item
                                    id
                                    ItemKind.Assistant
                                    id
                                    "MiKu and miku"
                                    ClientItemSource.Local
                                    ItemState.Complete
                        ]

                    let local =
                        { SearchState.init () with
                            query = TextEditor("miku")
                            page =
                                Some
                                    {
                                        entries = entries
                                        cursor = None
                                        snapshot = None
                                    }
                            selected = Some "b"
                        }

                    let frame: PanelRenderFrame =
                        {
                            state = ClientState.create "" "main"
                            panel = ClientPanel.create (PanelId 1L) "main" (PanelPage.Search local)
                            request = None
                            terminalLink = None
                            palette = palette
                            dispatch = ignore
                            width = 80
                            height = 12
                        }

                    let view = Search.view frame false local
                    let buffer = Ui.vertical view.body |> draw 80 12 palette

                    for id, bg in [ "a", palette.FindHighlightBackground; "b", palette.FindMatchBackground ] do
                        let x, y = locate buffer (id + " · MiKu and miku")

                        for offset in [ 4; 13 ] do
                            Expect.equal buffer[x + offset, y].Style.Foreground palette.MatchHighlight "match ink"
                            Expect.equal buffer[x + offset, y].Style.Background bg "match wash"

            testCase "Hub tree guides inherit the active, inactive and hover row backgrounds"
            <| fun () ->
                let p = palette ClientTheme.Dark
                let initial = ClientState.create "" "main"

                let session id parent =
                    {
                        snapshot =
                            { SessionSummary.ofDetail (QueryResponseFixtures.snapshot id) with
                                parent = parent
                                title = Some id
                            }
                        activity = "Idle"
                        priority = 0L
                        last_activity = 0L
                    }

                let page =
                    SessionPage.create
                        [
                            session "root" None
                            session "first" (Some "root")
                            session "second" (Some "root")
                        ]
                        None

                let hub =
                    { HubModel.Empty with
                        page = Some("", (HubPage.create (page.entries |> List.map _.snapshot.session) (page.cursor)))
                        expandedSessions = Set.singleton "root"
                        focusedRow = Some(HubRowId.Session "first")
                    }

                let panel = ClientPanel.create (PanelId 1L) initial.selected (PanelPage.Hub hub)

                let element =
                    ClientPresentationFixture.renderPanels
                        { palette = p; dispatch = ignore }
                        { initial with
                            panelStack = PanelStack.show (panel, [])
                            sessions = QueryResponseFixtures.listed page.entries
                        }
                        80
                        20

                let render focused hover = drawAt focused hover 80 20 p element
                let inactive = render "" ValueNone

                let y =
                    [ 0 .. inactive.Height - 1 ]
                    |> List.find (fun y -> (inactive.RowText y).Contains "├─ first")

                let x = (inactive.RowText y).IndexOf("├─ first", StringComparison.Ordinal)

                for buffer, tint in
                    [
                        inactive, p.InactiveSelectionTint
                        render (panel.listViewKey PanelList.Hub) ValueNone, p.SelectionTint
                        render "" (ValueSome(struct (x, y))), p.Hover
                    ] do
                    let rowStyle = buffer[x + 3, y].Style
                    Expect.equal rowStyle.Background tint "child label has the row background"
                    let ink = ColorPalette.ensureReadable tint rowStyle.Foreground p.TreeGuide

                    for column in x .. x + 1 do
                        Expect.equal buffer[column, y].Style.Foreground ink "guide ink is adjusted to the row tint"

                        Expect.equal
                            buffer[column, y].Style.Background
                            buffer[x + 3, y].Style.Background
                            "guide inherits the adjacent label background"

            testCase "unfocused lists retain the active marker, selection tint and section heading"
            <| fun () ->
                let p = palette ClientTheme.Light

                let spec =
                    {
                        Items = [ "Sessions"; "first"; "second" ] |> ImmutableArray.CreateRange
                        ValueColumns = ImmutableArray.Empty
                        StyledRanges = Map.empty
                        SectionHeaders = Set.singleton 0
                        Dividers = Set.empty
                        ActivateOnClick = true
                        ActiveWhenUnfocused = true
                        ViewKey = None
                        Selected = 1
                        OnFocus = ignore
                        OnActivate = ignore
                    }

                let buffer = Ui.listBox spec |> Ui.key "items" |> draw 40 3 p
                Expect.stringContains (buffer.RowText 1) "❯ first" "selection cue when another control has focus"
                Expect.equal buffer[2, 0].Style.Foreground p.SectionHeader "heading color"

                Expect.isTrue
                    ((buffer[2, 0].Style.Attributes &&& TextAttributes.Bold = TextAttributes.Bold))
                    "bold heading"

                Expect.equal buffer[2, 1].Style.Background p.InactiveSelectionTint "unfocused selection"
                readable p.ColorDepth buffer[2, 1].Style.Foreground buffer[2, 1].Style.Background

            testCase "context segments and legend symbols use the same four chart colors"
            <| fun () ->
                let palette = palette ClientTheme.Dark

                let state = ClientState.create "" "main"

                let frame: PanelRenderFrame =
                    {
                        state = state
                        panel = ClientPanel.create (PanelId 1L) "main" (PanelPage.Context None)
                        request = None
                        terminalLink = None
                        palette = palette
                        dispatch = ignore
                        width = 90
                        height = 28
                    }

                let value =
                    { QueryResponseFixtures.context with
                        context_window = 100L
                        reserved_output = 0L
                        estimated_input = 80L
                        system_instructions_tokens = 20L
                        builtin_tools_tokens = 20L
                        mcp_tools_tokens = 0L
                        user_tokens = 20L
                        assistant_tokens = 0L
                        summary_and_notices_tokens = 0L
                        tool_results_tokens = 20L
                    }

                let view = ContextPanel.view frame state false (Some value)
                let buffer = Ui.vertical view.body |> draw 90 28 palette

                for i, glyph in Seq.indexed "▓█▒▥" do
                    let ys =
                        [
                            for y in 0..27 do
                                let x = (buffer.RowText y).IndexOf glyph

                                if x >= 0 then
                                    Expect.equal buffer[x, y].Style.Foreground palette.ChartColors[i] "bar and legend"
                                    yield y
                        ]

                    Expect.isGreaterThanOrEqual ys.Length 2 "both bar and legend were rendered"

            testCase "code highlighting allocations scale with line length in the new language families"
            <| fun () ->
                for language, fragment in
                    [
                        "md", "[text](url) **x** "
                        "scss", ".a { --v: 2rem; } "
                        "js", "@dec const re = /a+/g; "
                        "yaml", "&anchor "
                    ] do
                    let lang = CodeHighlight.language language |> Option.get

                    let measure n =
                        let text = String.replicate n fragment
                        let start = GC.GetAllocatedBytesForCurrentThread()
                        let tokens, _ = CodeHighlight.line lang CodeHighlight.Normal text
                        let bytes = GC.GetAllocatedBytesForCurrentThread() - start
                        Expect.equal tokens.Length text.Length "UTF-16 positions"
                        bytes

                    measure 8 |> ignore
                    let small = measure 1024
                    Expect.isLessThan (measure 4096) (small * 5L) language

            testCase "diff backgrounds preserve copy text and yield to cell and graphics backdrops"
            <| fun () ->
                let p = palette ClientTheme.Light
                let text = "```diff\n-old\n+new\n```"
                let reader = TranscriptState().SetEntries([ entry text ]).Layout(40, 10)

                let bounds =
                    {
                        X = 0
                        Y = 0
                        Width = 40
                        Height = 10
                    }

                let canvas = ConversationView.elementFromSnapshot "diff" p reader ignore ignore

                for mode in [ 0; 1; 2 ] do
                    let buffer = CellBuffer(40, 10)
                    let backdrop = Rgb(33uy, 44uy, 55uy)

                    if mode = 1 then
                        buffer.Fill(0, 0, 40, 10, Style.Default |> Style.withBackground backdrop)
                        buffer.CaptureBackdrop()

                    if mode = 2 then
                        buffer.Raster <-
                            ValueSome
                                {
                                    Id = 1
                                    Format = GraphicsFormat.KittyPng
                                    Column = 0
                                    Row = 0
                                    Columns = 40
                                    Rows = 10
                                    Payload = Ascii [||]
                                }

                    match canvas.Node with
                    | Canvas spec -> spec.Draw(Painter(buffer, bounds, bounds))
                    | _ -> failtest "canvas expected"

                    let mutable visited = []

                    for y, row in Array.indexed reader.VisibleRows do
                        match row.FirstToken with
                        | Some TokenKind.Added
                        | Some TokenKind.Removed when row.style = Code ->
                            visited <- row.FirstToken.Value :: visited

                            let expected =
                                if mode = 1 then
                                    backdrop
                                elif mode = 2 then
                                    Default
                                elif row.FirstToken = Some TokenKind.Added then
                                    p.AddedBackground
                                else
                                    p.RemovedBackground

                            Expect.equal buffer[0, y].Style.Background expected "diff row background"

                            if mode = 0 then
                                Expect.isTrue buffer[39, y].NoSelect "tinted tail cannot be copied"

                            Expect.equal
                                ((buffer.RowText y).Trim())
                                (if row.FirstToken = Some TokenKind.Added then
                                     "+new"
                                 else
                                     "-old")
                                "no invented text"
                        | _ -> ()

                    Expect.equal
                        (List.sort visited)
                        (List.sort [ TokenKind.Added; TokenKind.Removed ])
                        $"both diff rows in mode {mode}"
        ]
