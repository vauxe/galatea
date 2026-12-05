namespace Galatea.Avatar

open System
open System.Buffers
open Galatea.Terminal

[<Struct>]
type private FrameState =
    | Disposed
    | Unavailable
    | Owned of cells: uint32 array * graphics: struct (byte array * int) voption

/// Exclusive ownership of packed GPU output. Dispose after consumption or replacement.
/// The five words per cell match Cell in adaptive.wgsl: glyph, FG, BG, material, height.
type CellFrame internal (columns: int, rows: int, ?graphicsFormat: GraphicsFormat, ?unavailable: bool) =
    let mutable state =
        if defaultArg unavailable false then
            Unavailable
        else
            Owned(ArrayPool<uint32>.Shared.Rent(columns * rows * 5), ValueNone)

    let format = defaultArg graphicsFormat GraphicsFormat.KittyPng

    let owned () =
        match state with
        | Owned(cells, graphics) -> struct (cells, graphics)
        | Unavailable -> invalidOp "The avatar viewport is unavailable."
        | Disposed -> raise (ObjectDisposedException "CellFrame")

    member _.Columns = columns
    member _.Rows = rows
    member _.GraphicsFormat = format

    member internal _.IsUnavailable =
        match state with
        | Unavailable -> true
        | _ -> false

    member internal _.SetGraphicsUtf8(bytes, length) =
        let struct (cells, previous) = owned ()

        match previous with
        | ValueSome(struct (buffer, _)) -> ArrayPool<byte>.Shared.Return buffer
        | _ -> ()

        state <- Owned(cells, ValueSome(struct (bytes, length)))

    member internal _.TryGetGraphicsUtf8() =
        let struct (_, graphics) = owned ()
        graphics

    member internal _.Buffer =
        let struct (cells, _) = owned ()
        cells

    member this.Words = ReadOnlySpan<uint32>(this.Buffer, 0, columns * rows * 5)

    interface IDisposable with
        member _.Dispose() =
            match state with
            | Disposed -> ()
            | Unavailable -> state <- Disposed
            | Owned(cells, graphics) ->
                state <- Disposed
                ArrayPool<uint32>.Shared.Return cells

                match graphics with
                | ValueSome(struct (bytes, _)) -> ArrayPool<byte>.Shared.Return bytes
                | _ -> ()
