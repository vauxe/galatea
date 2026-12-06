namespace Galatea.Avatar

open System
open System.IO
open System.Runtime.InteropServices
open StbImageSharp
open Galatea.App.Common.ResultWorkflow

[<Struct; StructLayout(LayoutKind.Sequential)>]
type Rgba32 =
    val R: byte
    val G: byte
    val B: byte
    val A: byte
    new(r, g, b, a) = { R = r; G = g; B = b; A = a }

type TextureImage =
    {
        Width: int
        Height: int
        Rgba: byte array
    }

    member this.Pixels = MemoryMarshal.Cast<byte, Rgba32>(ReadOnlySpan<byte> this.Rgba)
    member this.PixelCount = this.Rgba.Length / 4

    member this.Item
        with get (x, y) = this.Pixels[y * this.Width + x]

/// Cumulative base-level pixels, including shared maps and retained color-map copies.
type TextureBudget() =
    let mutable used = 0L

    member internal _.TryReserve(pixels: int64) =
        if pixels < 0L || pixels > 268435456L - used then
            false
        else
            used <- used + pixels
            true

    member internal _.Release(pixels: int64) = used <- used - pixels

    member this.Reserve(pixels: int64) =
        if not (this.TryReserve pixels) then
            invalidOp "Avatar textures exceed the combined 256 Mi-pixel budget."

module TextureImage =
    let internal validateBuffer (texture: TextureImage) =
        if
            texture.Width <= 0
            || texture.Height <= 0
            || obj.ReferenceEquals(texture.Rgba, (null: objnull))
            || texture.Rgba.Length % 4 <> 0
            || int64 (texture.Rgba.Length / 4) <> int64 texture.Width * int64 texture.Height
        then
            invalidArg
                "texture"
                "Texture dimensions must be positive and the RGBA buffer must contain four bytes per pixel."

    let private readTexture path read =
        try
            use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

            if input.Length > 128L * 1024L * 1024L then
                Error "Texture file exceeds 128 MiB."
            else
                read input
        with
        | :? IOException
        | :? InvalidDataException
        | :? ArgumentException
        | :? NotSupportedException
        | :? UnauthorizedAccessException as failure -> Error failure.Message

    let private inspect limit (input: Stream) =
        try
            let info = ImageInfo.FromStream input

            if not info.HasValue then
                Error "Unsupported or invalid texture image."
            else
                let info = info.Value

                if info.Width < 1 || info.Height < 1 || info.Width > limit || info.Height > limit then
                    Error $"Texture dimensions exceed {limit} by {limit}."
                else
                    Ok(struct (info.Width, info.Height))
        with :? InvalidOperationException as failure ->
            Error("Cannot inspect texture: " + failure.Message)

    let private decode width height (input: Stream) =
        try
            input.Position <- 0L
            let image = ImageResult.FromStream(input, ColorComponents.RedGreenBlueAlpha)

            if
                image.Width <> width
                || image.Height <> height
                || int64 image.Data.Length <> int64 width * int64 height * 4L
            then
                Error "Texture dimensions changed during decoding."
            else
                Ok
                    {
                        Width = width
                        Height = height
                        Rgba = image.Data
                    }
        // StbImageSharp reports unsupported or corrupt image data with InvalidOperationException.
        with :? InvalidOperationException as failure ->
            Error("Cannot decode texture: " + failure.Message)

    let private pmxTextureError detail =
        raise (InvalidDataException("PMX textures: " + detail))

    let internal inspectAndReserve reserve limit path =
        let struct (width, height) =
            readTexture path (inspect limit) |> Result.defaultWith pmxTextureError

        reserve (int64 width * int64 height)
        struct (width, height)

    let internal decodeUnchecked width height path =
        readTexture path (fun input ->
            result {
                let! dimensions = inspect (max width height) input
                do! check (dimensions = struct (width, height)) "Texture dimensions changed before decoding."
                return! decode width height input
            })
        |> Result.defaultWith pmxTextureError

    /// Inspect dimensions before decoding; one read-only stream supplies both operations.
    let tryLoad (budget: TextureBudget) limit path =
        readTexture path (fun input ->
            result {
                let! struct (width, height) = inspect limit input
                let pixels = int64 width * int64 height
                do! check (budget.TryReserve pixels) "Avatar textures exceed the combined 256 Mi-pixel budget."
                let mutable loaded = false

                try
                    let! image = decode width height input
                    loaded <- true
                    return image
                finally
                    if not loaded then
                        budget.Release pixels
            })

    let load budget limit path =
        tryLoad budget limit path |> Result.defaultWith invalidOp
