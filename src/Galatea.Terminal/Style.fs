namespace Galatea.Terminal

open System

/// A cell color. `Default` keeps the terminal's own foreground or background,
/// including a transparent or image background.
[<Struct>]
type Color =
    | Default
    /// A terminal palette entry: 0–15 are the theme's named colors.
    | Indexed of index: byte
    | Rgb of red: byte * green: byte * blue: byte

[<Flags>]
type TextAttributes =
    | None = 0
    | Bold = 1
    | Dim = 2
    | Italic = 4
    | Underline = 8
    | Reverse = 16
    | Strikethrough = 32

/// The line drawn by `TextAttributes.Underline`. Terminals without styled
/// underlines draw every style as a single line.
type UnderlineStyle =
    | Single = 1
    | Double = 2
    | Curly = 3
    | Dotted = 4
    | Dashed = 5

/// How one cell is drawn. `Link` is a hyperlink target, or empty for none.
[<Struct>]
type Style =
    { Foreground: Color
      Background: Color
      Attributes: TextAttributes
      Underline: UnderlineStyle
      UnderlineColor: Color
      Link: string }

    static member Default =
        { Foreground = Default
          Background = Default
          Attributes = TextAttributes.None
          Underline = UnderlineStyle.Single
          UnderlineColor = Default
          Link = "" }

module Style =
    let foreground color =
        { Style.Default with
            Foreground = color }

    let withBackground color (style: Style) = { style with Background = color }

    let withAttributes attributes (style: Style) =
        { style with
            Attributes = style.Attributes ||| attributes }

    let withLink target (style: Style) = { style with Link = target }
