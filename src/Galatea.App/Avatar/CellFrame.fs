namespace Galatea.Avatar

open System
open System.Buffers
open System.Text
open Galatea.Terminal

[<Struct>]
type private GraphicsPayload =
    | NoGraphics
    | Text of text: string
    | Utf8 of bytes: byte array * length: int * cached: string option

[<Struct>]
type private FrameState =
    | Disposed
    | Owned of cells: uint32 array * graphics: GraphicsPayload

/// Exclusive ownership of packed GPU output. Dispose after consumption or replacement.
/// The five words per cell match Cell in adaptive.wgsl: glyph, FG, BG, material, height.
type CellFrame
    internal
    (
        columns: int,
        rows: int,
        ?graphicsPngBase64: string,
        ?pooledPngBase64Utf8: byte array,
        ?pooledPngBase64Utf8Length: int,
        ?graphicsFormat: GraphicsFormat
    ) =
    let mutable state =
        let graphics =
            match pooledPngBase64Utf8, pooledPngBase64Utf8Length, graphicsPngBase64 with
            | Some bytes, Some length, cached -> Utf8(bytes, length, cached)
            | _, _, Some text -> Text text
            | _ -> NoGraphics

        Owned(ArrayPool<uint32>.Shared.Rent(columns * rows * 5), graphics)

    let format = defaultArg graphicsFormat GraphicsFormat.KittyPng

    let owned () =
        match state with
        | Owned(cells, graphics) -> struct (cells, graphics)
        | Disposed -> raise (ObjectDisposedException "CellFrame")

    member _.Columns = columns
    member _.Rows = rows
    member _.GraphicsFormat = format

    member internal _.SetGraphicsUtf8(bytes, length) =
        let struct (cells, previous) = owned ()

        match previous with
        | Utf8(buffer, _, _) -> ArrayPool<byte>.Shared.Return buffer
        | _ -> ()

        state <- Owned(cells, Utf8(bytes, length, None))

    member internal _.TryGetGraphicsUtf8() =
        match owned () with
        | struct (_, Utf8(bytes, length, _)) when length > 0 -> ValueSome(struct (bytes, length))
        | _ -> ValueNone

    member _.GraphicsPayload =
        let struct (cells, graphics) = owned ()

        match graphics with
        | Text text
        | Utf8(_, _, Some text) -> Some text
        | Utf8(bytes, length, None) when length > 0 ->
            let text = Encoding.ASCII.GetString(bytes, 0, length)
            state <- Owned(cells, Utf8(bytes, length, Some text))
            Some text
        | _ -> None

    member internal _.Buffer =
        let struct (cells, _) = owned ()
        cells

    member this.Words = ReadOnlySpan<uint32>(this.Buffer, 0, columns * rows * 5)

    interface IDisposable with
        member _.Dispose() =
            match state with
            | Disposed -> ()
            | Owned(cells, graphics) ->
                state <- Disposed
                ArrayPool<uint32>.Shared.Return cells

                match graphics with
                | Utf8(bytes, _, _) -> ArrayPool<byte>.Shared.Return bytes
                | _ -> ()
