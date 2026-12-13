namespace Galatea.Avatar

open System

[<Struct>]
type RectF =
    val Left: float32
    val Top: float32
    val Right: float32
    val Bottom: float32

    new(left, top, right, bottom) =
        {
            Left = left
            Top = top
            Right = right
            Bottom = bottom
        }

    member r.Width = r.Right - r.Left
    member r.Height = r.Bottom - r.Top
    member r.MidX = (r.Right + r.Left) * 0.5f
    member r.MidY = (r.Bottom + r.Top) * 0.5f
    member r.IsEmpty = r.Width <= 0.f || r.Height <= 0.f

    member r.Contains(s: RectF) =
        r.Left <= s.Left && r.Top <= s.Top && r.Right >= s.Right && r.Bottom >= s.Bottom

    static member Empty = RectF(0.f, 0.f, 0.f, 0.f)
    static member Create(x, y, w, h) = RectF(x, y, x + w, y + h)
    static member Create(w, h) = RectF(0.f, 0.f, w, h)

    static member Union(r: RectF, s: RectF) =
        RectF(min r.Left s.Left, min r.Top s.Top, max r.Right s.Right, max r.Bottom s.Bottom)

    static member Intersect(r: RectF, s: RectF) =
        RectF(max r.Left s.Left, max r.Top s.Top, min r.Right s.Right, min r.Bottom s.Bottom)

    member r.RotatedBounds(degrees: float32) =
        if degrees = 0.f then
            r
        else
            let radians = MathF.PI * (degrees % 360.f / 180.f)
            let c, s = abs (cos radians), abs (sin radians)
            let w, h = (c * r.Width + s * r.Height) * 0.5f, (s * r.Width + c * r.Height) * 0.5f
            RectF(r.MidX - w, r.MidY - h, r.MidX + w, r.MidY + h)

[<Struct>]
type internal RectI =
    val Left: int
    val Top: int
    val Right: int
    val Bottom: int

    new(left, top, right, bottom) =
        {
            Left = left
            Top = top
            Right = right
            Bottom = bottom
        }

    member r.Width = r.Right - r.Left
    member r.Height = r.Bottom - r.Top
    member r.IsEmpty = r.Width <= 0 || r.Height <= 0
    static member Empty = RectI(0, 0, 0, 0)

    static member Union(r: RectI, s: RectI) =
        RectI(min r.Left s.Left, min r.Top s.Top, max r.Right s.Right, max r.Bottom s.Bottom)

/// Row-major premultiplied sRGB RGBA8888.
type internal RgbaBitmap(width: int, height: int) =
    let pixels = Array.zeroCreate<byte>(Checked.(*) (Checked.(*) width height) 4)
    member _.Width = width
    member _.Height = height
    member _.RowBytes = width * 4
    member _.Pixels = pixels
