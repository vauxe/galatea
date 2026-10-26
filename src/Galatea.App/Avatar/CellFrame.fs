namespace Galatea.Avatar

open System
open System.Buffers

/// Exclusive ownership of packed GPU output. Dispose after consumption or replacement.
/// The five words per cell match Cell in adaptive.wgsl: glyph, FG, BG, material, height.
type CellFrame internal (columns: int, rows: int) =
    let mutable disposed = false
    let mutable buffer = ArrayPool<uint32>.Shared.Rent(columns * rows * 5)

    member _.Columns = columns
    member _.Rows = rows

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
