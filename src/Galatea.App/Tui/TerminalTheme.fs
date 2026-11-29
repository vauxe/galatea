namespace Galatea.Tui

open System
open Galatea.Terminal

/// Shared color roles on the native terminal canvas, adapting foregrounds to
/// OSC 11 background luminance when reported or named ANSI 16 roles otherwise.
type TerminalPalette =
    {
        /// Always `Color.Default` so the native terminal background shows through.
        Background: Color
        Foreground: Color
        /// Sunken surface for code wells and the dockable 3D stage.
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

    let private channels (color: Color) =
        match color with
        | Rgb(r, g, b) -> r, g, b
        | Indexed index -> ColorPalette.rgbOfIndex index
        | Default -> 0uy, 0uy, 0uy

    let private hex value =
        Rgb(byte (value >>> 16 &&& 255), byte (value >>> 8 &&& 255), byte (value &&& 255))

    let private luminance (color: Color) =
        let r, g, b = channels color

        let linear (channel: byte) =
            let value = float channel / 255.

            if value <= 0.04045 then
                value / 12.92
            else
                ((value + 0.055) / 1.055) ** 2.4

        0.2126 * linear r + 0.7152 * linear g + 0.0722 * linear b

    /// The WCAG contrast ratio between two colors.
    let contrast a b =
        let a, b = luminance a, luminance b
        (max a b + 0.05) / (min a b + 0.05)

    let private blend (a: Color) (b: Color) amount =
        let r1, g1, b1 = channels a
        let r2, g2, b2 = channels b

        let mix (x: byte) (y: byte) =
            byte (Math.Round(float x * (1. - amount) + float y * amount))

        Rgb(mix r1 r2, mix g1 g2, mix b1 b2)

    /// Native terminal canvas with semantic foreground roles. When the terminal
    /// reports its background via OSC 11, roles adapt to dark or light luminance;
    /// otherwise named ANSI 16 colors adapt to the terminal's own color scheme.
    let private createPalette
        (reportedBackground: (byte * byte * byte) option)
        (reportedForeground: (byte * byte * byte) option)
        =
        match reportedBackground with
        | None ->
            { Background = Default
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
              Link = Indexed 6uy
              Added = Indexed 2uy
              Removed = Indexed 1uy
              AddedBackground = Default
              RemovedBackground = Default
              Hunk = Indexed 6uy }
        | Some bgTuple ->
            let black, white = Rgb(0uy, 0uy, 0uy), Rgb(255uy, 255uy, 255uy)
            let background = rgb bgTuple
            let light = contrast black background > contrast white background
            let ink = if light then black else white

            let preferred =
                match reportedForeground with
                | Some fg when contrast (rgb fg) background >= 4.5 -> rgb fg
                | _ -> hex (if light then 0x10181B else 0xE8F6F5)

            let foreground =
                if contrast preferred background >= 4.5 then
                    preferred
                else
                    ink

            let shaded amount = blend background foreground amount

            let recessedWell =
                if not light && luminance background > 0.015 then
                    blend background black 0.25
                else
                    shaded 0.04

            let surface = shaded 0.07
            let floatingSurface = shaded 0.14
            let muted = hex (if light then 0x4A6570 else 0x8AAEC4)
            let hairline = blend background foreground 0.22
            let accent = hex (if light then 0x007A72 else 0x63E0C8)
            let secondaryAccent = hex (if light then 0xC81460 else 0xFF5CA2)
            let selectionTint = blend background accent (if light then 0.18 else 0.22)
            let selection = hex (if light then 0x289089 else 0x1C6B65)
            let selectedText = if light then white else hex 0xF4FFFD
            let addedBackground = blend background (hex 0x22c55e) (if light then 0.12 else 0.16)

            let removedBackground =
                blend background (hex 0xef4444) (if light then 0.12 else 0.16)

            let added = hex (if light then 0x0F764A else 0x5CE0B8)
            let removed = hex (if light then 0xB91C1C else 0xFF758F)

            { Background = Default
              Foreground = foreground
              RecessedWell = recessedWell
              Surface = surface
              FloatingSurface = floatingSurface
              Scrim = background
              Accent = accent
              SecondaryAccent = secondaryAccent
              Hairline = hairline
              ComposerBorder = blend background foreground (if light then 0.55 else 0.58)
              Muted = muted
              Attention = hex (if light then 0x9A5B00 else 0xFFC857)
              Error = hex (if light then 0xC91C1C else 0xFF6B7A)
              Selection = selection
              SelectedText = selectedText
              SelectionTint = selectionTint
              Hover = shaded 0.14
              Keyword = hex (if light then 0x7C3AED else 0xD29BF0)
              Literal = hex (if light then 0x0F764A else 0x6BE6B9)
              Comment = muted
              Number = hex (if light then 0xB45309 else 0xFFAB70)
              TypeName = accent
              Function = hex (if light then 0x1D4ED8 else 0x82B8FF)
              Link = accent
              Added = added
              Removed = removed
              AddedBackground = addedBackground
              RemovedBackground = removedBackground
              Hunk = accent }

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

    let createForCapabilities (capabilities: TerminalCapabilities) =
        let palette = createPalette capabilities.Background capabilities.Foreground

        if capabilities.Output.ColorDepth = Palette16 then
            { palette with SelectionTint = Default }
        else
            palette

    let createForBackground reportedBackground = createPalette reportedBackground None

    let avatarPalette =
        let palette = createForBackground (Some(10uy, 15uy, 21uy))
        let white = hex 0xFFFFFF
        let brightestScrim = blend white palette.Scrim 0.72

        let readable color =
            if contrast color brightestScrim >= 4.5 then
                color
            else
                blend color white 0.6

        { palette with
            ComposerBorder = readable palette.ComposerBorder
            Muted = readable palette.Muted
            SecondaryAccent = readable palette.SecondaryAccent
            Error = readable palette.Error
            Keyword = readable palette.Keyword
            Comment = readable palette.Comment
            Number = readable palette.Number
            Function = readable palette.Function
            Removed = readable palette.Removed }

    let foreground color = Style.foreground color

    /// Paint a selected text range using `SelectionTint` so legible syntax
    /// foregrounds survive selection instead of inverting to monochrome.
    let selectionStyle (palette: TerminalPalette) (baseStyle: Style) =
        if palette.SelectionTint = Default then
            { baseStyle with
                Foreground = palette.SelectedText
                Background = palette.Selection
                Attributes = baseStyle.Attributes ||| TextAttributes.Reverse }
        else
            let candidateFg =
                if baseStyle.Foreground = Default then
                    palette.Foreground
                else
                    baseStyle.Foreground

            if candidateFg <> Default && contrast candidateFg palette.SelectionTint >= 4.5 then
                { baseStyle with
                    Foreground = candidateFg
                    Background = palette.SelectionTint
                    Attributes = baseStyle.Attributes &&& ~~~TextAttributes.Reverse }
            else
                { baseStyle with
                    Foreground = palette.SelectedText
                    Background = palette.Selection
                    Attributes = baseStyle.Attributes &&& ~~~TextAttributes.Reverse }

    /// Control styles for the runtime.
    let theme (palette: TerminalPalette) =
        let unknown = palette.Foreground = Default && palette.Background = Default
        let noColor = unknown && palette.Accent = Default && palette.Muted = Default

        { Text = foreground palette.Foreground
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
                        TextAttributes.Bold }
          ListSelected =
            { Style.Default with
                Foreground = palette.Foreground
                Background = palette.SelectionTint
                Attributes =
                    TextAttributes.Bold
                    ||| (if palette.SelectionTint = Default then
                             TextAttributes.Reverse
                         else
                             TextAttributes.None) }
          Hover =
            { Style.Default with
                Foreground = palette.Foreground
                Background = palette.Hover
                Attributes =
                    if unknown then
                        TextAttributes.Underline
                    else
                        TextAttributes.None }
          Border =
            if noColor then
                Style.Default |> Style.withAttributes TextAttributes.Dim
            else
                foreground palette.Hairline
          FocusedBorder =
            foreground palette.Accent
            |> Style.withAttributes (if unknown then TextAttributes.Bold else TextAttributes.None)
          Surface = palette.Surface
          Scrim = palette.Scrim
          Placeholder =
            if noColor then
                Style.Default |> Style.withAttributes TextAttributes.Dim
            else
                foreground palette.Muted }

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
