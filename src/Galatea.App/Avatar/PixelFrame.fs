namespace Galatea.Avatar

open System
open System.Buffers

/// Exclusive ownership of resolved RGB24/material and height word pairs, before glyph fitting.
type PixelFrame internal (width: int, height: int) =
    let mutable disposed = false
    let mutable buffer = ArrayPool<uint32>.Shared.Rent(width * height * 2)

    member _.Width = width
    member _.Height = height

    member internal _.Buffer =
        ObjectDisposedException.ThrowIf(disposed, "PixelFrame")
        buffer

    member this.Words = ReadOnlySpan<uint32>(this.Buffer, 0, width * height * 2)

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                ArrayPool<uint32>.Shared.Return buffer
                buffer <- Array.empty
