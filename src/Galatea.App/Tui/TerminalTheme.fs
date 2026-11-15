namespace Galatea.Tui

open System
open Galatea.Terminal

/// Shared color roles. Auto preserves the terminal canvas; explicit appearances
/// provide a known background and foreground pair.
type TerminalPalette =
    {
        /// Default in Auto; explicit appearances paint the application canvas.
        Background: Color
        Foreground: Color
        /// Sunken surface for code wells and the dockable 3D stage.
        RecessedWell: Color
        /// Raised surface for input, user cards, and drawers.
        Surface: Color
        /// Floating surface for centered scrim modals and the omni-palette.
        FloatingSurface: Color
        /// Backdrop scrim target color used when dimming underlying layers.
        Scrim: Color
        Accent: Color
        /// Subtle structural rule foreground used for 1-cell borders and dividers.
        Hairline: Color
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

    let private reduced depth color =
        match color with
        | Rgb(r, g, b) ->
            match depth with
            | TrueColor -> color
            | Palette256 -> Indexed(ColorPalette.to256 (r, g, b))
            | Palette16 -> Indexed(ColorPalette.to16 (r, g, b))
        | _ -> color

    let private legibleAt depth ratio foreground background =
        contrast (reduced depth foreground) (reduced depth background) >= ratio

    let private defaultPalette =
        { Background = Default
          Foreground = Default
          RecessedWell = Default
          Surface = Default
          FloatingSurface = Default
          Scrim = Default
          Accent = Default
          Hairline = Default
          Muted = Default
          Attention = Default
          Error = Default
          Selection = Default
          SelectedText = Default
          SelectionTint = Default
          Hover = Default
          Keyword = Default
          Literal = Default
          Comment = Default
          Number = Default
          TypeName = Default
          Function = Default
          Link = Default
          Added = Default
          Removed = Default
          AddedBackground = Default
          RemovedBackground = Default
          Hunk = Default }

    /// Explicit appearances ignore terminal color reports. Auto retains the
    /// terminal canvas; an unknown background uses named ANSI colors for
    /// semantic text without painting over an unknown terminal background.
    let private createPalette
        legible
        appearance
        (reportedBackground: (byte * byte * byte) option)
        (reportedForeground: (byte * byte * byte) option)
        =
        match appearance, reportedBackground with
        | Auto, None ->
            { defaultPalette with
                Accent = Indexed 6uy
                Attention = Indexed 3uy
                Error = Indexed 1uy
                Link = Indexed 6uy }
        | _ ->
            let black, white = Rgb(0uy, 0uy, 0uy), Rgb(255uy, 255uy, 255uy)

            let background =
                match appearance with
                | HighContrastDark -> black
                | HighContrastLight -> white
                | Auto -> reportedBackground |> Option.map rgb |> Option.get

            let canvas = if appearance = Auto then Default else background
            let light = contrast black background > contrast white background
            let ink = if light then black else white

            let preferred =
                match reportedForeground with
                | Some fg when appearance = Auto && legible 7. (rgb fg) background -> rgb fg
                | _ -> hex (if light then 0x20252b else 0xe6edf3)

            let foreground =
                if appearance <> Auto then ink
                elif legible 7. preferred background then preferred
                else ink

            let shaded amount =
                let candidate = blend background foreground amount

                if legible 4.5 foreground candidate then
                    candidate
                else
                    background

            let recessedWell =
                if not light && luminance background > 0.015 then
                    let candidate = blend background black 0.25

                    if legible 4.5 foreground candidate then
                        candidate
                    else
                        background
                else
                    shaded 0.04

            let surface = shaded (if appearance = Auto then 0.07 else 0.10)

            let floatingSurface =
                if light && appearance = Auto then
                    let candidate = blend background white 0.55

                    if legible 4.5 foreground candidate then
                        candidate
                    else
                        shaded 0.14
                else
                    shaded (if appearance = Auto then 0.13 else 0.14)

            let readable candidate =
                [ background; recessedWell; surface; floatingSurface ]
                |> List.forall (fun s -> legible 4.5 candidate s)
                |> fun ok -> if ok then candidate else foreground

            let muted = readable (blend background foreground 0.75)

            let hairline =
                let candidate = blend background foreground 0.24

                if contrast candidate background >= 1.25 then
                    candidate
                else
                    muted

            let readableOn surface candidate =
                if legible 4.5 candidate surface then
                    candidate
                else
                    foreground

            let code value = readable (hex value)
            let addedBackground = blend background (hex 0x22c55e) (if light then 0.12 else 0.16)

            let removedBackground =
                blend background (hex 0xef4444) (if light then 0.12 else 0.16)

            let added = readableOn addedBackground (hex (if light then 0x15803d else 0xa6d189))

            let removed =
                readableOn removedBackground (hex (if light then 0xb91c1c else 0xe78284))

            let accent = readable (hex (if light then 0x005b8f else 0x7dd3fc))
            let focus = if legible 3. accent surface then accent else foreground

            let selectionTint =
                let primary = blend background accent (if light then 0.20 else 0.24)
                let secondary = blend background accent (if light then 0.12 else 0.16)

                if legible 4.5 foreground primary && legible 3. ink primary then
                    primary
                elif legible 4.5 foreground secondary then
                    secondary
                else
                    ink

            // The opposite high-contrast ink makes a selected range distinct
            // from every known canvas, including after 16-color reduction.
            { Background = canvas
              Foreground = foreground
              RecessedWell = recessedWell
              Surface = surface
              FloatingSurface = floatingSurface
              Scrim = background
              Accent = focus
              Hairline = hairline
              Muted = muted
              Attention = readable (hex (if light then 0x805000 else 0xf0be6e))
              Error = readable (hex (if light then 0xc30000 else 0xff6666))
              Selection = ink
              SelectedText = if light then white else black
              SelectionTint = selectionTint
              Hover = shaded 0.14
              Keyword = code (if light then 0x7c3aed else 0xca9ee6)
              Literal = code (if light then 0x15803d else 0xa6d189)
              Comment = muted
              Number = code (if light then 0xb45309 else 0xef9f76)
              TypeName = code (if light then 0x0f766e else 0x81c8be)
              Function = code (if light then 0x1d4ed8 else 0x8caaee)
              Link = accent
              Added = added
              Removed = removed
              AddedBackground = addedBackground
              RemovedBackground = removedBackground
              Hunk = accent }

    /// The active terminal depth determines which role colors survive output reduction.
    let createForCapabilities (preferences: ClientPreferences) (capabilities: TerminalCapabilities) =
        if preferences.colorEnabled then
            createPalette
                (legibleAt capabilities.Output.ColorDepth)
                preferences.appearance
                capabilities.Background
                capabilities.Foreground
        else
            defaultPalette

    /// The active terminal depth determines which role colors survive output reduction.
    let createForPreferences (preferences: ClientPreferences) depth reportedBackground =
        if preferences.colorEnabled then
            createPalette (legibleAt depth) preferences.appearance reportedBackground None
        else
            defaultPalette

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
    let theme (simpleSymbols: bool) (palette: TerminalPalette) =
        let unknown = palette.Foreground = Default && palette.Background = Default
        let noColor = unknown && palette.Muted = Default

        { Text = foreground palette.Foreground
          Muted =
            if noColor then
                Style.Default |> Style.withAttributes TextAttributes.Dim
            else
                foreground palette.Muted
          Accent =
            foreground palette.Accent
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
                        TextAttributes.None }
          Hover =
            { Style.Default with
                Foreground = palette.Foreground
                Background = palette.Hover
                Attributes =
                    if unknown then
                        TextAttributes.Underline
                    else
                        TextAttributes.None }
          Border = foreground palette.Hairline
          FocusedBorder =
            foreground palette.Accent
            |> Style.withAttributes (if unknown then TextAttributes.Bold else TextAttributes.None)
          Surface = palette.Surface
          Scrim = palette.Scrim
          Placeholder =
            if noColor then
                Style.Default |> Style.withAttributes TextAttributes.Dim
            else
                foreground palette.Muted
          SimpleSymbols = simpleSymbols }

    let strong palette (text: string) =
        Ui.span text (foreground palette.Foreground |> Style.withAttributes TextAttributes.Bold)

    let secondary palette (text: string) =
        let style =
            if palette.Muted = Default && palette.Foreground = Default then
                Style.Default |> Style.withAttributes TextAttributes.Dim
            else
                foreground palette.Muted

        Ui.span text style

    /// One row of styled text, sized to its content.
    let line (parts: Span list) =
        Ui.spans Clip [ parts ]
        |> Ui.fixedWidth (parts |> List.sumBy (fun part -> TextWidth.measure part.Text))
        |> Ui.fixedHeight 1

    /// A sunken surface for code wells and the dockable 3D stage.
    let recessed palette child =
        Ui.paint (Style.Default |> Style.withBackground palette.RecessedWell) child

    /// A subtly shaded surface for input, cards, and drawers.
    let raised palette child =
        Ui.paint (Style.Default |> Style.withBackground palette.Surface) child

    /// An elevated surface for centered scrim modals and command palettes.
    let floating palette child =
        Ui.paint (Style.Default |> Style.withBackground palette.FloatingSurface) child

    /// The editor occupies the same footprint with or without focus.
    let composer palette child = raised palette child
