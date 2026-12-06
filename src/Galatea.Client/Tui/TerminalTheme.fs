namespace Galatea.Tui

open System
open Galatea.App.Common
open Galatea.Terminal

/// Shared color roles on the native terminal canvas, adapting foregrounds to
/// OSC 11 background luminance when reported or named ANSI 16 roles otherwise.
type TerminalPalette =
    {
        /// Auto uses the native canvas; explicit presets own the canvas above ANSI 16.
        Background: Color
        CursorColor: Color
        Placeholder: Color
        Info: Color
        MatchHighlight: Color
        SlashCommand: Color
        EditedFile: Color
        Gauge: Color
        GaugeWarning: Color
        GaugeError: Color
        KeycapForeground: Color
        SectionHeader: Color
        AlertNote: Color
        AlertTip: Color
        AlertImportant: Color
        AlertWarning: Color
        AlertCaution: Color
        ListMarker: Color
        TableBorder: Color
        HeadingPunctuation: Color
        Macro: Color
        Variable: Color
        Section: Color
        Regex: Color
        FindMatchBackground: Color
        FindHighlightBackground: Color
        KeycapBackground: Color
        SlashCommandBackground: Color
        InactiveSelectionTint: Color
        CheckpointRule: Color
        TreeGuide: Color
        ChartColors: Color array
        GroupColors: Color array
        IndentGuides: Color array
        Foreground: Color
        /// Stage canvas for code wells and the character backdrop.
        RecessedWell: Color
        /// Raised surface for input, user cards, and drawers.
        Surface: Color
        /// Floating surface for overlays and the omni-palette.
        FloatingSurface: Color
        /// Backdrop scrim target color used when dimming underlying layers.
        Scrim: Color
        /// Primary phosphor carrier accent (Miku cyan on dark, studio teal on light).
        Accent: Color
        /// Secondary modulation accent (01 electric magenta) for user beams, compaction threshold, and interlocks.
        SecondaryAccent: Color
        /// Subtle structural rule foreground used for 1-cell borders and dividers.
        Hairline: Color
        ComposerBorder: Color
        Muted: Color
        Attention: Color
        Error: Color
        Selection: Color
        SelectedText: Color
        /// Translucent selection wash that preserves legible syntax foregrounds.
        SelectionTint: Color
        Hover: Color
        /// Syntax colors for code, readable on the code surface.
        Keyword: Color
        Literal: Color
        Comment: Color
        Number: Color
        TypeName: Color
        Function: Color
        Operator: Color
        Punctuation: Color
        Constant: Color
        Property: Color
        Heading: Color
        InlineCode: Color
        Quote: Color
        Link: Color
        /// Diff lines: text colors and tinted row backgrounds.
        Added: Color
        Removed: Color
        AddedBackground: Color
        RemovedBackground: Color
        Hunk: Color
    }

/// Shared visual roles for controls and custom text surfaces.
module TerminalTheme =
    let private rgb value =
        let r, g, b = value
        Rgb(r, g, b)

    let private hex value =
        Rgb(byte (value >>> 16 &&& 255), byte (value >>> 8 &&& 255), byte (value &&& 255))

    let contrast = ColorPalette.contrast

    let private ansi =
        {
            Background = Default
            CursorColor = Default
            Placeholder = Indexed 8uy
            Info = Indexed 6uy
            MatchHighlight = Indexed 3uy
            SlashCommand = Indexed 6uy
            EditedFile = Indexed 4uy
            Gauge = Indexed 6uy
            GaugeWarning = Indexed 3uy
            GaugeError = Indexed 1uy
            KeycapForeground = Indexed 6uy
            SectionHeader = Indexed 6uy
            AlertNote = Indexed 4uy
            AlertTip = Indexed 2uy
            AlertImportant = Indexed 5uy
            AlertWarning = Indexed 3uy
            AlertCaution = Indexed 1uy
            ListMarker = Indexed 2uy
            TableBorder = Indexed 8uy
            HeadingPunctuation = Indexed 3uy
            Macro = Indexed 5uy
            Variable = Indexed 6uy
            Section = Indexed 3uy
            Regex = Indexed 2uy
            FindMatchBackground = Default
            FindHighlightBackground = Default
            KeycapBackground = Default
            SlashCommandBackground = Default
            InactiveSelectionTint = Default
            CheckpointRule = Indexed 8uy
            TreeGuide = Indexed 8uy
            ChartColors =
                [|
                    Indexed 5uy
                    Indexed 4uy
                    Indexed 2uy
                    Indexed 3uy
                    Indexed 11uy
                    Indexed 1uy
                |]
            GroupColors = [| Indexed 6uy; Indexed 5uy; Indexed 2uy; Indexed 4uy; Indexed 3uy |]
            IndentGuides = [| Indexed 8uy |]
            Foreground = Default
            RecessedWell = Default
            Surface = Default
            FloatingSurface = Default
            Scrim = Default
            Accent = Indexed 6uy
            SecondaryAccent = Indexed 5uy
            Hairline = Indexed 8uy
            ComposerBorder = Indexed 6uy
            Muted = Indexed 8uy
            Attention = Indexed 3uy
            Error = Indexed 1uy
            Selection = Default
            SelectedText = Indexed 6uy
            SelectionTint = Default
            Hover = Default
            Keyword = Indexed 5uy
            Literal = Indexed 2uy
            Comment = Indexed 8uy
            Number = Indexed 3uy
            TypeName = Indexed 6uy
            Function = Indexed 4uy
            Operator = Indexed 5uy
            Punctuation = Indexed 6uy
            Constant = Indexed 3uy
            Property = Indexed 4uy
            Heading = Indexed 3uy
            InlineCode = Indexed 6uy
            Quote = Indexed 6uy
            Link = Indexed 6uy
            Added = Indexed 2uy
            Removed = Indexed 1uy
            AddedBackground = Default
            RemovedBackground = Default
            Hunk = Indexed 6uy
        }

    let private quantized =
        function
        | Rgb(r, g, b) -> ColorPalette.to256 (r, g, b) |> ColorPalette.rgbOfIndex |> rgb
        | color -> color

    let private black, white = hex 0, hex 0xFFFFFF
    let private surfaces colors = colors @ List.map quantized colors

    let private worstContrast backgrounds color =
        backgrounds |> List.map (contrast color) |> List.min

    let private strongestInk backgrounds =
        if worstContrast backgrounds black > worstContrast backgrounds white then
            black
        else
            white

    // Palette256 rounds again at output. Check that rendered pair too, so a
    // barely readable RGB foreground cannot fall below 4.5 after quantization.
    let private readableOn backgrounds ink color =
        let worst = backgrounds |> List.minBy (contrast ink)
        let adjusted = ColorPalette.ensureReadable worst ink color

        let readable candidate =
            let rounded = quantized candidate

            backgrounds
            |> List.forall (fun background ->
                contrast candidate background >= 4.5 && contrast rounded background >= 4.5)

        if readable adjusted then
            adjusted
        else
            seq { 1..255 }
            |> Seq.map (fun step -> ColorPalette.blend adjusted ink (float step / 255.))
            |> Seq.tryFind readable
            |> Option.defaultWith (fun () ->
                [ adjusted; ink; black; white ]
                |> List.maxBy (fun candidate ->
                    min (worstContrast backgrounds candidate) (worstContrast backgrounds (quantized candidate))))

    let private createPalette custom theme reportedBackground reportedForeground =
        match theme, reportedBackground with
        | ClientTheme.Auto, None -> ansi
        | _ ->
            let automatic = theme = ClientTheme.Auto
            let native = reportedBackground |> Option.map rgb

            let preferLight bg = contrast black bg > contrast white bg

            let data =
                match custom, theme with
                | Some data, _ -> data
                | None, ClientTheme.Light -> BuiltInThemes.light
                | None, ClientTheme.Auto when Option.exists preferLight native -> BuiltInThemes.light
                | _ -> BuiltInThemes.dark

            let defaults =
                if data.isLight then
                    BuiltInThemes.light
                else
                    BuiltInThemes.dark

            let first keys =
                List.tryPick (fun key -> Map.tryFind key data.colors) keys

            let fallback key = Map.find key defaults.colors

            let sample key related =
                first (key :: related) |> Option.defaultWith (fun () -> fallback key)

            let editor =
                (first [ "editor.background" ]
                 |> Option.orElse data.globalBackground
                 |> Option.defaultWith (fun () -> fallback "editor.background"))
                    .color

            let paint = VsCodeTheme.composite editor
            let color key related = sample key related |> paint

            let syntax scopes semantics fallback =
                scopes
                |> List.tryPick (VsCodeTheme.tryToken data)
                |> Option.orElseWith (fun () -> semantics |> List.tryPick (fun key -> data.semanticTokens.TryFind key))
                |> Option.map paint
                |> Option.defaultWith fallback

            let seedSyntax key () = defaults.scopes[key] |> paint

            let keyword =
                syntax
                    [ "keyword.control"; "keyword"; "storage.type"; "storage" ]
                    [ "keyword" ]
                    (seedSyntax "keyword.control")

            let literal =
                syntax [ "string"; "string.quoted" ] [ "string" ] (seedSyntax "string")

            let comment =
                syntax [ "comment"; "comment.line"; "comment.block" ] [ "comment" ] (seedSyntax "comment")

            let func =
                syntax
                    [ "entity.name.function"; "support.function" ]
                    [ "function"; "method" ]
                    (seedSyntax "entity.name.function")

            let heading = syntax [ "markup.heading"; "entity.name.section" ] [] (fun () -> func)
            let error = color "errorForeground" [ "editorError.foreground"; "terminal.ansiRed" ]
            let warning = color "editorWarning.foreground" [ "terminal.ansiYellow" ]

            let added =
                first [ "gitDecoration.addedResourceForeground"; "editorGutter.addedBackground" ]
                |> Option.map paint
                |> Option.defaultWith (fun () ->
                    syntax [ "markup.inserted"; "string" ] [] (fun () ->
                        fallback "gitDecoration.addedResourceForeground" |> paint))

            let removed =
                syntax [ "markup.deleted"; "keyword.other.unsafe.rust" ] [] (fun () ->
                    first
                        [
                            "gitDecoration.deletedResourceForeground"
                            "editorError.foreground"
                            "errorForeground"
                        ]
                    |> Option.map paint
                    |> Option.defaultWith (seedSyntax "keyword.other.unsafe.rust"))

            let canvas = Option.defaultValue editor (if automatic then native else None)

            let light =
                if automatic then
                    preferLight canvas
                else
                    strongestInk (surfaces [ canvas ]) = black

            let ink = if light then black else white
            let away = if light then white else black
            // Community themes may mix opposite-polarity surfaces. Move only fills
            // that cannot carry the common text ink at both supported color depths.
            let safeFill fill =
                let safe candidate =
                    contrast ink candidate >= 4.5 && contrast ink (quantized candidate) >= 4.5

                if safe fill then
                    fill
                else
                    seq { 1..255 }
                    |> Seq.map (fun step -> ColorPalette.blend fill away (float step / 255.))
                    |> Seq.find safe

            let background = if automatic then canvas else safeFill canvas
            let surfaceInk = if contrast ink background >= 9. then ink else away

            let nativeSurface amount =
                ColorPalette.blend background surfaceInk amount |> readableOn [ ink ] away

            let stage = if automatic then nativeSurface 0.04 else background

            let surface =
                if automatic then
                    nativeSurface 0.07
                else
                    first [ "sideBar.background"; "panel.background" ]
                    |> Option.map paint
                    |> Option.defaultWith (fun () -> nativeSurface 0.07)
                    |> safeFill

            let floating =
                if automatic then
                    nativeSurface 0.14
                else
                    first [ "editorWidget.background"; "quickInput.background"; "menu.background" ]
                    |> Option.map paint
                    |> Option.defaultWith (fun () -> nativeSurface 0.13)
                    |> safeFill

            let wash color amount =
                let tint = ColorPalette.blend background color amount

                if automatic then
                    // On mid-gray native canvases, do not spend the small contrast
                    // budget on overlays: preserve hue while moving away from ink.
                    let minimum = min 7. (contrast ink background)

                    seq { 0..255 }
                    |> Seq.map (fun step -> ColorPalette.blend tint away (float step / 255.))
                    |> Seq.find (fun candidate ->
                        contrast ink candidate >= minimum
                        && contrast ink (quantized candidate) >= minimum)
                else
                    safeFill tint

            let washed (sample: VsCodeTheme.Swatch) = wash sample.color sample.alpha

            let overlay keys tint opacity =
                first keys
                |> Option.map washed
                |> Option.defaultWith (fun () -> wash tint opacity)

            let hover =
                overlay [ "list.hoverBackground"; "toolbar.hoverBackground" ] keyword 0.12

            let selectionTint =
                overlay [ "editor.selectionBackground"; "list.activeSelectionBackground" ] keyword 0.22

            let addedBackground =
                overlay [ "diffEditor.insertedLineBackground"; "diffEditor.insertedTextBackground" ] added 0.14

            let removedBackground =
                overlay [ "diffEditor.removedLineBackground"; "diffEditor.removedTextBackground" ] removed 0.14

            let findMatchBackground =
                overlay [ "editor.findMatchBackground"; "list.filterMatchBackground" ] warning 0.24

            let findHighlightBackground =
                overlay [ "editor.findMatchHighlightBackground"; "list.filterMatchBackground" ] keyword 0.16

            let keycapBackground =
                overlay [ "keybindingLabel.background"; "badge.background" ] keyword 0.08

            let slashCommandBackground =
                overlay [ "chat.slashCommandBackground"; "badge.background" ] keyword 0.10

            let inactiveSelectionTint =
                overlay [ "list.inactiveSelectionBackground"; "editor.inactiveSelectionBackground" ] keyword 0.14

            let backgrounds =
                let painted =
                    [
                        stage
                        surface
                        floating
                        hover
                        selectionTint
                        inactiveSelectionTint
                        keycapBackground
                        slashCommandBackground
                        findMatchBackground
                        findHighlightBackground
                    ]

                if automatic then
                    background :: surfaces painted
                else
                    surfaces (background :: painted)

            let readable = readableOn backgrounds ink

            let editorFg =
                first [ "editor.foreground" ]
                |> Option.orElse data.globalForeground
                |> Option.orElseWith (fun () -> first [ "foreground" ])
                |> Option.defaultWith (fun () -> fallback "editor.foreground")
                |> paint

            let preferred =
                if automatic then
                    reportedForeground
                    |> Option.map rgb
                    |> Option.defaultValue (if light then hex 0x1B282E else editorFg)
                else
                    editorFg

            let foreground = readable preferred

            let selection =
                color "button.background" [ "list.activeSelectionBackground"; "focusBorder" ]

            let selection =
                let backgrounds = surfaces [ selection ]

                if worstContrast backgrounds (strongestInk backgrounds) >= 4.5 then
                    selection
                else
                    safeFill selection

            let buttonBackgrounds = surfaces [ selection ]

            let structural key related =
                VsCodeTheme.composite background (sample key related)

            {
                Background = if automatic then Default else background
                RecessedWell = stage
                Surface = surface
                FloatingSurface = floating
                Scrim =
                    if automatic then
                        readableOn [ ink ] away background
                    else
                        first [ "editorCursor.background" ]
                        |> Option.map paint
                        |> Option.filter (fun c -> contrast ink c > contrast ink background)
                        |> Option.orElseWith (fun () ->
                            first [ "widget.shadow" ]
                            |> Option.filter (fun s -> s.alpha = 1.)
                            |> Option.map paint)
                        |> Option.defaultWith (fun () -> ColorPalette.blend background away 0.15)
                        |> safeFill
                Selection = selection
                SelectedText =
                    readableOn
                        buttonBackgrounds
                        (strongestInk buttonBackgrounds)
                        (color "button.foreground" [ "list.activeSelectionForeground"; "editor.foreground" ])
                Foreground = foreground
                Hover = hover
                SelectionTint = selectionTint
                AddedBackground = addedBackground
                RemovedBackground = removedBackground
                FindMatchBackground = findMatchBackground
                FindHighlightBackground = findHighlightBackground
                KeycapBackground = keycapBackground
                SlashCommandBackground = slashCommandBackground
                InactiveSelectionTint = inactiveSelectionTint
                Hairline = structural "widget.border" [ "panel.border"; "contrastBorder" ]
                ComposerBorder = readable (structural "panel.border" [ "widget.border"; "contrastBorder" ])
                CheckpointRule = structural "chat.checkpointSeparator" [ "panel.border"; "widget.border" ]
                TreeGuide = structural "tree.indentGuidesStroke" [ "editorIndentGuide.background1"; "widget.border" ]
                CursorColor = color "terminalCursor.foreground" [ "editorCursor.foreground"; "editor.foreground" ]
                Placeholder =
                    readable (
                        color "input.placeholderForeground" [ "descriptionForeground"; "editorInlayHint.foreground" ]
                    )
                Info = readable (color "editorInfo.foreground" [ "terminal.ansiBlue" ])
                MatchHighlight = readable (color "list.highlightForeground" [ "focusBorder"; "textLink.foreground" ])
                SlashCommand = readable (color "chat.slashCommandForeground" [ "textLink.foreground"; "focusBorder" ])
                EditedFile =
                    readable (
                        color
                            "chat.editedFileForeground"
                            [ "gitDecoration.modifiedResourceForeground"; "editorInfo.foreground" ]
                    )
                Gauge = readable (color "gauge.foreground" [ "editorInfo.foreground"; "terminal.ansiBlue" ])
                GaugeWarning =
                    readable (color "gauge.warningForeground" [ "editorWarning.foreground"; "terminal.ansiYellow" ])
                GaugeError =
                    readable (
                        color
                            "gauge.errorForeground"
                            [ "editorError.foreground"; "errorForeground"; "terminal.ansiRed" ]
                    )
                KeycapForeground = readable (color "keybindingLabel.foreground" [ "foreground"; "editor.foreground" ])
                SectionHeader = readable (color "settings.headerForeground" [ "sideBarTitle.foreground"; "foreground" ])
                AlertNote =
                    readable (color "markdownAlert.note.foreground" [ "editorInfo.foreground"; "terminal.ansiBlue" ])
                AlertTip =
                    readable (
                        color
                            "markdownAlert.tip.foreground"
                            [ "gitDecoration.addedResourceForeground"; "terminal.ansiGreen" ]
                    )
                AlertImportant = readable (color "markdownAlert.important.foreground" [ "terminal.ansiMagenta" ])
                AlertWarning =
                    readable (
                        color "markdownAlert.warning.foreground" [ "editorWarning.foreground"; "terminal.ansiYellow" ]
                    )
                AlertCaution =
                    readable (color "markdownAlert.caution.foreground" [ "editorError.foreground"; "errorForeground" ])
                Muted = readable (color "descriptionForeground" [ "editorInlayHint.foreground"; "foreground" ])
                SecondaryAccent =
                    readable (color "editorCursor.foreground" [ "terminalCursor.foreground"; "focusBorder" ])
                Attention = readable warning
                Error = readable error
                Link = readable (color "textLink.foreground" [ "terminal.ansiCyan"; "focusBorder" ])
                Added = readableOn (backgrounds @ surfaces [ addedBackground ]) ink added
                ListMarker =
                    readable (
                        syntax [ "markup.list"; "punctuation.definition.list.begin.markdown" ] [] (fun () -> keyword)
                    )
                TableBorder =
                    readable (
                        syntax [ "markup.table"; "punctuation.separator" ] [] (fun () ->
                            structural "widget.border" [ "panel.border" ])
                    )
                HeadingPunctuation =
                    readable (
                        syntax [ "punctuation.definition.heading.markdown"; "markup.heading" ] [] (fun () -> heading)
                    )
                Macro =
                    readable (
                        syntax
                            [
                                "meta.decorator"
                                "entity.name.function.macro"
                                "entity.name.function.preprocessor"
                                "meta.preprocessor"
                            ]
                            [ "macro"; "decorator" ]
                            (seedSyntax "meta.decorator")
                    )
                Variable =
                    readable (
                        syntax
                            [ "variable.other.normal.shell"; "variable.other"; "variable" ]
                            [ "variable" ]
                            (seedSyntax "variable.other.normal.shell")
                    )
                Section =
                    readable (
                        syntax
                            [
                                "entity.name.section.group-title.ini"
                                "entity.name.section"
                                "entity.name.class"
                                "entity.name.type"
                            ]
                            [ "class"; "namespace" ]
                            (seedSyntax "entity.name.section.group-title.ini")
                    )
                Regex = readable (syntax [ "string.regexp"; "string" ] [ "regexp" ] (seedSyntax "string.regexp"))
                Accent = readable keyword
                Keyword = readable keyword
                Literal = readable literal
                Comment = readable comment
                Number = readable (syntax [ "constant.numeric" ] [ "number" ] (seedSyntax "constant.numeric"))
                Constant =
                    readable (
                        syntax
                            [ "constant.language"; "constant.other"; "constant" ]
                            [ "enumMember"; "constant" ]
                            (seedSyntax "constant.language")
                    )
                TypeName =
                    readable (
                        syntax
                            [ "entity.name.type"; "support.type"; "entity.name.class" ]
                            [ "type"; "class"; "interface" ]
                            (seedSyntax "entity.name.type")
                    )
                Function = readable func
                Operator = readable (syntax [ "keyword.operator" ] [ "operator" ] (seedSyntax "keyword.operator"))
                Punctuation =
                    readable (
                        syntax
                            [ "punctuation.separator"; "punctuation.definition"; "punctuation" ]
                            []
                            (seedSyntax "punctuation.separator")
                    )
                Property =
                    readable (
                        syntax
                            [
                                "variable.other.property"
                                "support.type.property-name"
                                "entity.other.attribute-name"
                                "variable.other.member"
                            ]
                            [ "property"; "parameter" ]
                            (seedSyntax "variable.other.property")
                    )
                Heading = readable heading
                InlineCode =
                    readable (syntax [ "markup.inline.raw"; "markup.raw"; "markup.fenced_code" ] [] (fun () -> literal))
                Quote = readable (syntax [ "markup.quote" ] [] (fun () -> comment))
                Removed = readableOn (backgrounds @ surfaces [ removedBackground ]) ink removed
                Hunk = readable keyword
                ChartColors =
                    [|
                        for name, ansiName in
                            [
                                "purple", "Magenta"
                                "blue", "Blue"
                                "green", "Green"
                                "orange", "BrightYellow"
                                "yellow", "Yellow"
                                "red", "Red"
                            ] -> readable (color ("charts." + name) [ "terminal.ansi" + ansiName ])
                    |]
                GroupColors =
                    [|
                        for index, ansiName in Array.indexed [| "Cyan"; "Blue"; "Green"; "Magenta"; "Yellow" |] ->
                            readable (color $"scmGraph.foreground{index + 1}" [ "terminal.ansi" + ansiName ])
                    |]
                IndentGuides =
                    [|
                        for index in 1..6 ->
                            structural
                                $"editorIndentGuide.background{index}"
                                [ "editorIndentGuide.background1"; "tree.indentGuidesStroke"; "panel.border" ]
                    |]
            }

    let private lightStage struct (r: byte, g: byte, b: byte) =
        let linear channel =
            let value = float32 channel / 255.f

            if value <= 0.04045f then
                value / 12.92f
            else
                MathF.Pow((value + 0.055f) / 1.055f, 2.4f)

        let rgb = Numerics.Vector3(linear r, linear g, linear b)

        let root a b c =
            MathF.Cbrt(Numerics.Vector3.Dot(rgb, Numerics.Vector3(a, b, c)))

        let lms =
            Numerics.Vector3(
                root 0.4122214708f 0.5363325363f 0.0514459929f,
                root 0.2119034982f 0.6806995451f 0.1073969566f,
                root 0.0883024619f 0.2817188376f 0.6299787005f
            )

        Numerics.Vector3.Dot(lms, Numerics.Vector3(0.2104542553f, 0.7936177850f, -0.0040720468f))
        >= 0.5f

    let stageColors (palette: TerminalPalette) =
        let backdrop =
            match palette.RecessedWell with
            | Rgb(r, g, b) -> struct (r, g, b)
            | _ -> struct (7uy, 11uy, 16uy)

        let foreground =
            match palette.Foreground with
            | Rgb(r, g, b) -> struct (r, g, b)
            | _ when lightStage backdrop -> struct (0x10uy, 0x18uy, 0x1Buy)
            | _ -> struct (0xE8uy, 0xF6uy, 0xF5uy)

        struct (backdrop, foreground)

    let internal ansi16WithBackdrop backdrop =
        { ansi with
            RecessedWell = backdrop.RecessedWell
            Scrim = backdrop.Scrim
        }

    let resolveWith (customThemes: Map<string, VsCodeTheme.CustomTheme>) theme (capabilities: TerminalCapabilities) =
        let theme, custom =
            match theme with
            | _ when capabilities.Output.ColorDepth = Palette16 -> ClientTheme.Auto, None
            | ClientTheme.Custom id ->
                match customThemes.TryFind id with
                | Some custom -> theme, Some custom.data
                | None -> ClientTheme.Auto, None
            | _ -> theme, None

        let palette =
            createPalette custom theme capabilities.Background capabilities.Foreground

        if capabilities.Output.ColorDepth = Palette16 then
            ansi16WithBackdrop palette
        else
            palette

    let resolve theme capabilities =
        resolveWith Map.empty theme capabilities

    let createForCapabilities capabilities = resolve ClientTheme.Auto capabilities

    let createForBackground reportedBackground =
        createPalette None ClientTheme.Auto reportedBackground None

    let private backdropContrast (palette: TerminalPalette) =
        match palette.Scrim with
        | Rgb _ as scrim ->
            let ink = strongestInk (surfaces [ scrim ])
            let referenceScrim = ColorPalette.blend ink scrim 0.72

            // Mid-gray scrims can exhaust this polarity's contrast budget.
            // Do not let ensureReadable flip text to the opposite polarity.
            if contrast ink referenceScrim < 4.5 then
                None
            else
                let backgrounds =
                    if contrast ink (quantized referenceScrim) >= 4.5 then
                        [ referenceScrim; quantized referenceScrim ]
                    else
                        [ referenceScrim ]

                let painted =
                    [
                        palette.RecessedWell
                        palette.Surface
                        palette.FloatingSurface
                        palette.SelectionTint
                        palette.InactiveSelectionTint
                        palette.Hover
                        palette.AddedBackground
                        palette.RemovedBackground
                    ]
                    |> List.filter (function
                        | Rgb _ -> true
                        | _ -> false)

                Some(ink, backgrounds @ surfaces painted)
        | _ -> None

    let private liftColor ink backgrounds =
        function
        | Rgb _ as color -> readableOn backgrounds ink color
        | color -> color

    let internal backdropForeground (palette: TerminalPalette) =
        match backdropContrast palette with
        | Some(ink, backgrounds) -> liftColor ink backgrounds palette.Foreground
        | None -> palette.Foreground

    let internal transparentChrome (palette: TerminalPalette) =
        if
            palette.Background = Default
            && palette.KeycapBackground = Default
            && palette.SlashCommandBackground = Default
            && palette.FindMatchBackground = Default
            && palette.FindHighlightBackground = Default
        then
            palette
        else
            { palette with
                Background = Default
                KeycapBackground = Default
                SlashCommandBackground = Default
                FindMatchBackground = Default
                FindHighlightBackground = Default
            }

    let overBackdrop (palette: TerminalPalette) =
        let transparent = transparentChrome palette

        match backdropContrast palette with
        | Some(ink, backgrounds) ->
            let readable = liftColor ink backgrounds
            let selectedText = readable palette.SelectedText
            // A button keeps its own fill even when its text also has to read on the scrim.
            let selection =
                match palette.Selection, selectedText with
                | Rgb _, Rgb _ when selectedText <> palette.SelectedText ->
                    let backgrounds = surfaces [ selectedText ]
                    readableOn backgrounds (strongestInk backgrounds) palette.Selection
                | _ -> palette.Selection

            { transparent with
                SelectedText = selectedText
                Selection = selection
                Foreground = readable palette.Foreground
                Placeholder = readable palette.Placeholder
                Info = readable palette.Info
                MatchHighlight = readable palette.MatchHighlight
                SlashCommand = readable palette.SlashCommand
                EditedFile = readable palette.EditedFile
                Gauge = readable palette.Gauge
                GaugeWarning = readable palette.GaugeWarning
                GaugeError = readable palette.GaugeError
                KeycapForeground = readable palette.KeycapForeground
                SectionHeader = readable palette.SectionHeader
                AlertNote = readable palette.AlertNote
                AlertTip = readable palette.AlertTip
                AlertImportant = readable palette.AlertImportant
                AlertWarning = readable palette.AlertWarning
                AlertCaution = readable palette.AlertCaution
                ListMarker = readable palette.ListMarker
                TableBorder = readable palette.TableBorder
                HeadingPunctuation = readable palette.HeadingPunctuation
                Macro = readable palette.Macro
                Variable = readable palette.Variable
                Section = readable palette.Section
                Regex = readable palette.Regex
                ChartColors = Array.map readable palette.ChartColors
                GroupColors = Array.map readable palette.GroupColors
                ComposerBorder = readable palette.ComposerBorder
                Muted = readable palette.Muted
                Accent = readable palette.Accent
                SecondaryAccent = readable palette.SecondaryAccent
                Attention = readable palette.Attention
                Error = readable palette.Error
                Keyword = readable palette.Keyword
                Literal = readable palette.Literal
                Comment = readable palette.Comment
                Number = readable palette.Number
                Constant = readable palette.Constant
                TypeName = readable palette.TypeName
                Function = readable palette.Function
                Operator = readable palette.Operator
                Punctuation = readable palette.Punctuation
                Property = readable palette.Property
                Heading = readable palette.Heading
                InlineCode = readable palette.InlineCode
                Quote = readable palette.Quote
                Link = readable palette.Link
                Added = readable palette.Added
                Removed = readable palette.Removed
                Hunk = readable palette.Hunk
            }
        | _ -> transparent

    let avatarPalette = createPalette None ClientTheme.Dark None None |> overBackdrop

    let canvasStyle (palette: TerminalPalette) (painter: Painter) =
        let background =
            if painter.Buffer.HasBackdrop || painter.Buffer.HasGraphics then
                Default
            else
                palette.Background

        Style.Default |> Style.withBackground background

    let canvas backdropActive (palette: TerminalPalette) child =
        if backdropActive || palette.Background = Default then
            child
        else
            Ui.paint (Style.Default |> Style.withBackground palette.Background) child

    let foreground color = Style.foreground color

    let reasoningEffortStyle (palette: TerminalPalette) (effort: string) =
        match ReasoningEffort.tryFind effort |> Option.map _.tier with
        | Some EffortTier.None -> foreground palette.Muted
        | Some EffortTier.Minimal -> foreground palette.Accent
        | Some EffortTier.Low -> foreground palette.Literal
        | Some EffortTier.Medium -> foreground palette.Function
        | Some EffortTier.High -> foreground palette.Attention
        | Some EffortTier.ExtraHigh ->
            let style = foreground palette.Number

            if palette.Number = palette.Attention then
                style |> Style.withAttributes TextAttributes.Bold
            else
                style
        | Some EffortTier.Maximum -> foreground palette.SecondaryAccent
        | Some EffortTier.Ultra -> foreground palette.Keyword |> Style.withAttributes TextAttributes.Bold
        | _ -> foreground palette.Foreground

    let fieldLabel (palette: TerminalPalette) =
        foreground palette.Muted |> Style.withAttributes TextAttributes.Dim

    let fieldLabelSpan palette text = Ui.span text (fieldLabel palette)

    let inputWell (palette: TerminalPalette) (child: Element) =
        if palette.Surface = Default then
            child
        else
            Ui.paint
                { Style.Default with
                    Background = palette.Surface
                }
                child

    /// Paint a selected text range using `SelectionTint` so legible syntax
    /// foregrounds survive selection instead of inverting to monochrome.
    let selectionStyle (palette: TerminalPalette) (baseStyle: Style) =
        if palette.SelectionTint = Default then
            { baseStyle with
                Foreground = palette.SelectedText
                Background = palette.Selection
                Attributes = baseStyle.Attributes ||| TextAttributes.Reverse
            }
        else
            let candidateFg =
                if baseStyle.Foreground = Default then
                    palette.Foreground
                else
                    baseStyle.Foreground

            let backgrounds = surfaces [ palette.SelectionTint ]

            { baseStyle with
                Foreground = readableOn backgrounds (strongestInk backgrounds) candidateFg
                Background = palette.SelectionTint
                Attributes = baseStyle.Attributes &&& ~~~TextAttributes.Reverse
            }

    /// Control styles for the runtime.
    let theme (palette: TerminalPalette) =
        let unknown = palette.Foreground = Default && palette.Background = Default
        let noColor = unknown && palette.Accent = Default && palette.Muted = Default

        let listForeground =
            let tint = palette.SelectionTint

            if tint = Default then
                palette.Foreground
            else
                let backgrounds = surfaces [ tint ]
                readableOn backgrounds (strongestInk backgrounds) palette.Foreground

        {
            CursorColor = palette.CursorColor
            SectionHeader = foreground palette.SectionHeader |> Style.withAttributes TextAttributes.Bold
            ListInactiveSelected =
                foreground palette.Foreground
                |> Style.withBackground palette.InactiveSelectionTint
                |> Style.withAttributes TextAttributes.Bold
            Text = foreground palette.Foreground
            Muted =
                if noColor then
                    Style.Default |> Style.withAttributes TextAttributes.Dim
                else
                    foreground palette.Muted
            Accent =
                foreground palette.Accent
                |> Style.withAttributes (if unknown then TextAttributes.Bold else TextAttributes.None)
            SecondaryAccent =
                foreground palette.SecondaryAccent
                |> Style.withAttributes (if unknown then TextAttributes.Bold else TextAttributes.None)
            Attention =
                foreground palette.Attention
                |> Style.withAttributes (if unknown then TextAttributes.Bold else TextAttributes.None)
            Error =
                foreground palette.Error
                |> Style.withAttributes (if unknown then TextAttributes.Bold else TextAttributes.None)
            Selected =
                { Style.Default with
                    Foreground = palette.SelectedText
                    Background = palette.Selection
                    Attributes =
                        if unknown then
                            TextAttributes.Reverse
                        else
                            TextAttributes.Bold
                }
            ListSelected =
                { Style.Default with
                    Foreground = listForeground
                    Background = palette.SelectionTint
                    Attributes =
                        TextAttributes.Bold
                        ||| (if palette.SelectionTint = Default then
                                 TextAttributes.Reverse
                             else
                                 TextAttributes.None)
                }
            Hover =
                { Style.Default with
                    Foreground = palette.Foreground
                    Background = palette.Hover
                    Attributes =
                        if unknown then
                            TextAttributes.Underline
                        else
                            TextAttributes.None
                }
            Border =
                if noColor then
                    Style.Default |> Style.withAttributes TextAttributes.Dim
                else
                    foreground palette.Hairline
            FocusedBorder =
                foreground palette.SecondaryAccent
                |> Style.withAttributes (if unknown then TextAttributes.Bold else TextAttributes.None)
            Surface = palette.Surface
            Scrim = palette.Scrim
            Placeholder =
                if noColor then
                    Style.Default |> Style.withAttributes TextAttributes.Dim
                else
                    foreground palette.Placeholder
        }

    let strong palette (text: string) =
        Ui.span text (foreground palette.Foreground |> Style.withAttributes TextAttributes.Bold)

    let secondary palette (text: string) =
        let style =
            if palette.Muted = Default && palette.Foreground = Default then
                Style.Default |> Style.withAttributes TextAttributes.Dim
            else
                foreground palette.Muted

        Ui.span text style

    /// The editor occupies the same footprint with or without focus.
    let composer child = Ui.paint Style.Default child
