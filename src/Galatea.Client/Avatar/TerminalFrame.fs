namespace Galatea.Avatar

open System
open System.Collections.Concurrent
open Galatea.Terminal

/// Converts only frames selected for presentation. No GPU or animation policy.
module TerminalFrame =
    let private glyphText =
        Func<int, PreparedGlyph>(fun cp -> PreparedGlyph.Create(Char.ConvertFromUtf32 cp))

    let private glyphs = ConcurrentDictionary<int, PreparedGlyph>()

    /// Immutable compact snapshot. Event handlers may retain it after another frame is presented.
    /// Copy once at presentation; pooled GPU storage never escapes its owner.
    type Image(frame: CellFrame) =
        let columns, rows = frame.Columns, frame.Rows
        let packed = frame.Words.ToArray()
        let graphicsFormat = frame.GraphicsFormat

        let graphicsPayload =
            match frame.TryGetGraphicsUtf8() with
            | ValueSome(struct (bytes, length)) -> Some(Ascii(bytes.AsSpan(0, length).ToArray()))
            | ValueNone -> frame.GraphicsPayload |> Option.map GraphicsPayload.FromText

        let offset x y =
            if x < 0 || y < 0 || x >= columns || y >= rows then
                invalidArg "x" "Cell is outside the image."

            (y * columns + x) * 5

        let color c =
            Rgb(byte (c >>> 16), byte (c >>> 8), byte c)

        member _.Width = columns
        member _.Height = rows
        member _.GraphicsFormat = graphicsFormat
        member internal _.HasGraphics = graphicsPayload.IsSome
        member _.GraphicsPayload = graphicsPayload |> Option.map string
        member internal _.CopyWordsTo(destination: Span<uint32>) = packed.AsSpan().CopyTo destination

        member _.Background(x, y) = color packed[offset x y + 2]

        member _.Hit(x, y) =
            let i = offset x y
            struct (int packed[i + 3] - 1, BitConverter.UInt32BitsToSingle packed[i + 4])

        member _.Draw(painter: Painter, ?enableGraphics: bool) =
            match graphicsPayload with
            | Some payload when
                defaultArg enableGraphics false
                && painter.Width >= columns
                && painter.Height >= rows
                ->
                painter.PlaceGraphics(42, 0, 0, columns, rows, payload, format = graphicsFormat)
            | _ ->
                for y in 0 .. min rows painter.Height - 1 do
                    for x in 0 .. min columns painter.Width - 1 do
                        let i = (y * columns + x) * 5

                        let style =
                            Style.foreground (color packed[i + 1])
                            |> Style.withBackground (color packed[i + 2])

                        painter.WriteGlyph(x, y, glyphs.GetOrAdd(int packed[i], glyphText), style)
