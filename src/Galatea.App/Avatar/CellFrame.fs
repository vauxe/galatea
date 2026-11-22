namespace Galatea.Avatar

open System
open System.Buffers
open System.Text
open Galatea.Terminal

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
    let mutable disposed = false
    let mutable buffer = ArrayPool<uint32>.Shared.Rent(columns * rows * 5)
    let mutable utf8Buf = defaultArg pooledPngBase64Utf8 Array.empty
    let mutable utf8Len = defaultArg pooledPngBase64Utf8Length 0
    let mutable cachedPayload = graphicsPngBase64
    let format = defaultArg graphicsFormat GraphicsFormat.KittyPng

    member _.Columns = columns
    member _.Rows = rows
    member _.GraphicsFormat = format

    member internal _.SetGraphicsUtf8(bytes, length) =
        utf8Buf <- bytes
        utf8Len <- length

    member internal _.TryGetGraphicsUtf8() =
        ObjectDisposedException.ThrowIf(disposed, "CellFrame")

        if utf8Len > 0 then
            ValueSome(struct (utf8Buf, utf8Len))
        else
            ValueNone

    member _.GraphicsPayload =
        ObjectDisposedException.ThrowIf(disposed, "CellFrame")

        match cachedPayload with
        | Some s -> Some s
        | None ->
            if utf8Len > 0 then
                let s = Encoding.ASCII.GetString(utf8Buf, 0, utf8Len)
                cachedPayload <- Some s
                Some s
            else
                None

    member this.GraphicsPngBase64 =
        if format = GraphicsFormat.KittyPng then
            this.GraphicsPayload
        else
            ObjectDisposedException.ThrowIf(disposed, "CellFrame")
            None

    member internal _.Buffer =
        ObjectDisposedException.ThrowIf(disposed, "CellFrame")
        buffer

    member this.Words = ReadOnlySpan<uint32>(this.Buffer, 0, columns * rows * 5)

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                ArrayPool<uint32>.Shared.Return buffer
                buffer <- Array.empty

                if utf8Buf.Length > 0 then
                    ArrayPool<byte>.Shared.Return utf8Buf
                    utf8Buf <- Array.empty
