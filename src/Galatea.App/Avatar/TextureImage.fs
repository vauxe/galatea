namespace Galatea.Avatar

open System
open System.IO
open System.Runtime.InteropServices
open StbImageSharp

[<Struct; StructLayout(LayoutKind.Sequential)>]
type Rgba32 =
    val R: byte
    val G: byte
    val B: byte
    val A: byte
    new(r, g, b, a) = { R = r; G = g; B = b; A = a }

type TextureImage =
    { Width: int
      Height: int
      Pixels: Rgba32 array }

    member this.Item
        with get (x, y) = this.Pixels[y * this.Width + x]

/// Cumulative base-level pixels, including shared maps and retained color-map copies.
type TextureBudget() =
    let mutable used = 0L

    member _.Reserve(pixels: int64) =
        if pixels < 0L || pixels > 268435456L - used then
            invalidOp "Avatar textures exceed the combined 256 Mi-pixel budget."

        used <- used + pixels

module TextureImage =
    let private copyPixels (data: byte array) =
        MemoryMarshal.Cast<byte, Rgba32>(data.AsSpan()).ToArray()

    let internal inspectAndReserve (budget: TextureBudget) limit path =
        use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        if input.Length > 128L * 1024L * 1024L then
            invalidOp "Texture file exceeds 128 MiB."

        let info = ImageInfo.FromStream input

        if not info.HasValue then
            invalidOp "Unsupported or invalid texture image."

        let info = info.Value

        if info.Width < 1 || info.Height < 1 || info.Width > limit || info.Height > limit then
            invalidOp (sprintf "Texture dimensions exceed %d by %d." limit limit)

        budget.Reserve(int64 info.Width * int64 info.Height)
        struct (info.Width, info.Height)

    let internal decodeUnchecked expectedWidth expectedHeight path =
        let fileBytes =
            use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

            if input.Length > 128L * 1024L * 1024L then
                invalidOp "Texture file exceeds 128 MiB."

            let buf = Array.zeroCreate<byte> (int input.Length)
            input.ReadExactly buf
            buf

        let image = ImageResult.FromMemory(fileBytes, ColorComponents.RedGreenBlueAlpha)

        if
            image.Width <> expectedWidth
            || image.Height <> expectedHeight
            || image.Data.Length <> expectedWidth * expectedHeight * 4
        then
            invalidOp "Texture dimensions changed during decoding."

        { Width = image.Width
          Height = image.Height
          Pixels = copyPixels image.Data }

    /// Inspect dimensions before decoding; one read-only stream supplies both operations.
    let load (budget: TextureBudget) limit path =
        use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        if input.Length > 128L * 1024L * 1024L then
            invalidOp "Texture file exceeds 128 MiB."

        let info = ImageInfo.FromStream input

        if not info.HasValue then
            invalidOp "Unsupported or invalid texture image."

        let info = info.Value

        if info.Width < 1 || info.Height < 1 || info.Width > limit || info.Height > limit then
            invalidOp (sprintf "Texture dimensions exceed %d by %d." limit limit)

        budget.Reserve(int64 info.Width * int64 info.Height)
        input.Position <- 0L
        let image = ImageResult.FromStream(input, ColorComponents.RedGreenBlueAlpha)

        if
            image.Width <> info.Width
            || image.Height <> info.Height
            || image.Data.Length <> info.Width * info.Height * 4
        then
            invalidOp "Texture dimensions changed during decoding."

        { Width = image.Width
          Height = image.Height
          Pixels = copyPixels image.Data }
