module internal Galatea.App.ImageFixture

open System
open System.IO
open Galatea.Avatar
open OneImage

let singlePixelGif () =
    Convert.FromBase64String "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAICRAEAOw=="

module Colors =
    let coral = Rgba32(255uy, 127uy, 80uy, 255uy)
    let blue = Rgba32(0uy, 0uy, 255uy, 255uy)
    let red = Rgba32(255uy, 0uy, 0uy, 255uy)
    let lime = Rgba32(0uy, 255uy, 0uy, 255uy)
    let cyan = Rgba32(0uy, 255uy, 255uy, 255uy)
    let yellow = Rgba32(255uy, 255uy, 0uy, 255uy)
    let white = Rgba32(255uy, 255uy, 255uy, 255uy)
    let black = Rgba32(0uy, 0uy, 0uy, 255uy)
    let transparent = Rgba32(0uy, 0uy, 0uy, 0uy)
    let orangeRed = Rgba32(255uy, 69uy, 0uy, 255uy)
    let magenta = Rgba32(255uy, 0uy, 255uy, 255uy)
    let mediumSeaGreen = Rgba32(60uy, 179uy, 113uy, 255uy)
    let withAlpha a (c: Rgba32) = Rgba32(c.R, c.G, c.B, a)

let setPixel (bitmap: RgbaBitmap) x y (color: Rgba32) =
    let i = y * bitmap.RowBytes + 4 * x

    let scale c =
        byte ((int c * int color.A + 127) / 255)

    bitmap.Pixels[i] <- scale color.R
    bitmap.Pixels[i + 1] <- scale color.G
    bitmap.Pixels[i + 2] <- scale color.B
    bitmap.Pixels[i + 3] <- color.A

let fillRect (bitmap: RgbaBitmap) (rect: RectF) color =
    for y = max 0 (int rect.Top) to min bitmap.Height (int rect.Bottom) - 1 do
        for x = max 0 (int rect.Left) to min bitmap.Width (int rect.Right) - 1 do
            setPixel bitmap x y color

let fill (bitmap: RgbaBitmap) color =
    fillRect bitmap (RectF.Create(float32 bitmap.Width, float32 bitmap.Height)) color

let encode (format: IImageFormat) options (image: Image) =
    use stream = new MemoryStream()
    image.Save(stream, format, options)
    stream.ToArray()

let png (bitmap: RgbaBitmap) =
    let pixels =
        Array.init (bitmap.Width * bitmap.Height) (fun i ->
            let p = bitmap.Pixels
            let alpha = int p[i * 4 + 3]

            let straight channel =
                if alpha = 0 then
                    0uy
                else
                    byte (min 255 ((int p[i * 4 + channel] * 255 + alpha / 2) / alpha))

            Rgba32(straight 0, straight 1, straight 2, byte alpha))

    Image.FromPixels<Rgba32>(ReadOnlySpan pixels, bitmap.Width, bitmap.Height)
    |> encode PngFormat.Instance (SaveOptions())

let solidPng width height color =
    Image.FromPixels<Rgba32>(ReadOnlySpan(Array.create (width * height) color), width, height)
    |> encode PngFormat.Instance (SaveOptions())
