namespace Galatea.Tui

open System
open Hex1b
open Hex1b.Surfaces
open Hex1b.Theming
open Hex1b.Widgets

/// Shared visual roles for framework controls and custom text surfaces.
module internal TerminalTheme =
    let private color rgb =
        Hex1bColor.FromRgb(byte (rgb >>> 16 &&& 255), byte (rgb >>> 8 &&& 255), byte (rgb &&& 255))

    let private role name fallback =
        Hex1bThemeElement<Hex1bColor>("Galatea." + name, Func<_>(fun () -> color fallback))

    let foreground = GlobalTheme.ForegroundColor
    let surface = role "Surface" 0x1e252e
    let accent = role "Accent" 0x7dd3fc
    let outline = role "Outline" 0x6e7681
    let muted = role "Muted" 0x9eaab8
    let attention = role "Attention" 0xf0be6e

    let strong text = text, foreground, CellAttributes.Bold
    let secondary text = text, muted, CellAttributes.None

    // Surface cells use null for an inherited background. An explicit Default
    // value is serialized as RGB black by Hex1b 0.168.0's surface renderer.
    let surfaceBackground (color: Hex1bColor) =
        if color.IsDefault then Nullable() else Nullable color

    // TextBlock measures ANSI escapes as content. Keep style out of the text
    // and paint the whole row so shorter updates cannot leave old characters.
    let text parts =
        let width =
            parts |> List.sumBy (fun (value, _, _) -> DisplayWidth.GetStringWidth value)

        SurfaceWidget(
            Func<SurfaceLayerContext, System.Collections.Generic.IEnumerable<SurfaceLayer>>(fun context ->
                [| context.Layer(
                       Action<Surface>(fun surface ->
                           let background = context.Theme.Get(GlobalTheme.BackgroundColor) |> surfaceBackground

                           surface.WriteText(
                               0,
                               0,
                               String(' ', surface.Width),
                               Nullable(context.Theme.Get foreground),
                               background,
                               CellAttributes.None
                           )
                           |> ignore

                           let mutable x = 0

                           for value, color, attributes in parts do
                               surface.WriteText(
                                   x,
                                   0,
                                   value,
                                   Nullable(context.Theme.Get color),
                                   background,
                                   attributes
                               )
                               |> ignore

                               x <- x + DisplayWidth.GetStringWidth value)
                   ) |])
        )
            .FixedWidth(width)
            .FixedHeight(1)

    let private onSurface (theme: Hex1bTheme) =
        let background = theme.Get surface

        theme
            .Set(GlobalTheme.BackgroundColor, background)
            .Set(EditorTheme.BackgroundColor, background)
            .Set(EditorTheme.CursorForegroundColor, background)
            .Set(ListTheme.BackgroundColor, background)
            .Set(ButtonTheme.BackgroundColor, background)

    let raised child =
        ThemePanelWidget(Func<Hex1bTheme, Hex1bTheme>(onSurface), child)

    let composer focused child =
        ThemePanelWidget(
            Func<Hex1bTheme, Hex1bTheme>(fun theme ->
                (onSurface theme)
                    .Set(BorderTheme.BorderColor, theme.Get(if focused then accent else outline))
                    .Set(BorderTheme.TitleColor, theme.Get(if focused then accent else foreground))),
            child
        )

    let private luminance (color: Hex1bColor) =
        let linear channel =
            let value = float channel / 255.

            if value <= 0.04045 then
                value / 12.92
            else
                ((value + 0.055) / 1.055) ** 2.4

        0.2126 * linear color.R + 0.7152 * linear color.G + 0.0722 * linear color.B

    let private contrast a b =
        let a, b = luminance a, luminance b
        (max a b + 0.05) / (min a b + 0.05)

    let private blend (a: Hex1bColor) (b: Hex1bColor) amount =
        let mix x y =
            byte (Math.Round(float x * (1. - amount) + float y * amount))

        Hex1bColor.FromRgb(mix a.R b.R, mix a.G b.G, mix a.B b.B)

    /// Use OSC 11 for contrast calculations, leaving the main background to the
    /// terminal so its transparency and background image remain visible.
    let create backgroundRgb =
        let background = color backgroundRgb

        let light =
            contrast Hex1bColor.Black background > contrast Hex1bColor.White background

        let ink = if light then Hex1bColor.Black else Hex1bColor.White
        let preferred = color (if light then 0x20252b else 0xe6edf3)

        let foregroundColor =
            if contrast preferred background >= 7. then
                preferred
            else
                ink

        let shaded amount =
            let candidate = blend background foregroundColor amount

            if contrast foregroundColor candidate >= 4.5 then
                candidate
            else
                background

        let surfaceColor = shaded 0.06

        let readable candidate =
            if min (contrast candidate background) (contrast candidate surfaceColor) >= 4.5 then
                candidate
            else
                foregroundColor

        let accentColor = readable (color (if light then 0x005b8f else 0x7dd3fc))
        let mutedColor = readable (blend background foregroundColor 0.75)
        let attentionColor = readable (color (if light then 0x805000 else 0xf0be6e))
        let selection = color 0x3e5989
        let selectedText = Hex1bColor.White
        let hover = shaded 0.1

        Hex1bTheme("Galatea")
            .Set(surface, surfaceColor)
            .Set(accent, accentColor)
            .Set(outline, mutedColor)
            .Set(muted, mutedColor)
            .Set(attention, attentionColor)
            .Set(GlobalTheme.ForegroundColor, foregroundColor)
            .Set(GlobalTheme.BackgroundColor, Hex1bColor.Default)
            .Set(BorderTheme.BorderColor, mutedColor)
            .Set(BorderTheme.TitleColor, foregroundColor)
            .Set(BorderTheme.TopLeftCorner, "╭")
            .Set(BorderTheme.TopRightCorner, "╮")
            .Set(BorderTheme.BottomLeftCorner, "╰")
            .Set(BorderTheme.BottomRightCorner, "╯")
            .Set(EditorTheme.ForegroundColor, foregroundColor)
            .Set(EditorTheme.BackgroundColor, Hex1bColor.Default)
            .Set(EditorTheme.CursorForegroundColor, background)
            .Set(EditorTheme.CursorBackgroundColor, foregroundColor)
            .Set(EditorTheme.SelectionForegroundColor, selectedText)
            .Set(EditorTheme.SelectionBackgroundColor, selection)
            .Set(ListTheme.ForegroundColor, foregroundColor)
            .Set(ListTheme.BackgroundColor, Hex1bColor.Default)
            .Set(ListTheme.SelectedForegroundColor, selectedText)
            .Set(ListTheme.SelectedBackgroundColor, selection)
            .Set(ListTheme.HoveredForegroundColor, foregroundColor)
            .Set(ListTheme.HoveredBackgroundColor, hover)
            .Set(ButtonTheme.ForegroundColor, foregroundColor)
            .Set(ButtonTheme.BackgroundColor, Hex1bColor.Default)
            .Set(ButtonTheme.FocusedForegroundColor, selectedText)
            .Set(ButtonTheme.FocusedBackgroundColor, selection)
            .Set(ButtonTheme.HoveredForegroundColor, foregroundColor)
            .Set(ButtonTheme.HoveredBackgroundColor, hover)
            .Set(MouseTheme.ShowCursor, false)
