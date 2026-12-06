module internal Galatea.Imaging.ImageInput

open System
open System.Buffers
open System.Buffers.Binary
open System.IO
open System.IO.Compression
open System.Numerics
open OneImage

let options (formats: IImageFormat list) limits =
    let config = ImageConfiguration()

    for format in formats do
        config.Add format |> ignore

    LoadOptions(Configuration = config, Limits = limits, Validate = true, AutoOrient = false)

let private incomplete () =
    raise (InvalidDataException "Invalid or incomplete image data.")

// OneImage decodes complete pixel rows even if the container terminator was lost.
let private crcTable =
    Array.init 256 (fun i ->
        let mutable value = uint32 i

        for _ = 1 to 8 do
            value <- (value >>> 1) ^^^ (if value &&& 1u = 0u then 0u else 0xedb88320u)

        value)

// ZLibStream checks Adler-32 but normally accepts underlying EOF as a short read.
// Only the zlib end marker may terminate this stream.
type private IdatStream(buffer: byte[]) =
    inherit MemoryStream(buffer, 0, buffer.Length, true, false)

    do base.SetLength(0)

    override this.Read(buffer, offset, count) =
        if count > 0 && this.Position = this.Length then
            incomplete ()

        base.Read(buffer, offset, count)

    override this.Read(buffer: Span<byte>) =
        if not buffer.IsEmpty && this.Position = this.Length then
            incomplete ()

        base.Read(buffer)

let private scanlineBytes (info: ImageInfo) (png: PngInfo) =
    let channels =
        match png.ColorType with
        | 0
        | 3 -> 1
        | 2 -> 3
        | 4 -> 2
        | 6 -> 4
        | _ -> incomplete ()

    let pass (x, y, dx, dy) =
        let width = (info.Width - x + dx - 1) / dx
        let height = (info.Height - y + dy - 1) / dy
        let bits = int64 width * int64 (channels * png.BitDepth)

        if width = 0 then
            0L
        else
            int64 height * (1L + (bits + 7L) / 8L)

    if png.Interlaced then
        [
            (0, 0, 8, 8)
            (4, 0, 8, 8)
            (0, 4, 4, 8)
            (2, 0, 4, 4)
            (0, 2, 2, 4)
            (1, 0, 2, 2)
            (0, 1, 1, 2)
        ]
        |> List.sumBy pass
    else
        pass (0, 0, 1, 1)

let private idat = "IDAT"B
let private iccp = "iCCP"B
let private iend = "IEND"B
let private iccProfile = "ICC_PROFILE\000"B
let private webpExtended = "VP8X"B

let private checkPngChunks (data: byte[]) compressedBuffer readBuffer info png =
    use compressed = new IdatStream(compressedBuffer)
    let mutable hasIcc = false
    let mutable pos = 8
    let mutable ended = false

    while not ended do
        if data.Length - pos < 12 then
            incomplete ()

        let length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4))

        if length > uint32 (data.Length - pos - 12) then
            incomplete ()

        let count = int length
        let chunk = ReadOnlySpan(data, pos + 4, count + 4)

        let crc =
            BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan<byte>(data, pos + 8 + count, 4))

        let mutable checksum = UInt32.MaxValue

        for b in chunk do
            checksum <- crcTable[int (byte checksum ^^^ b)] ^^^ (checksum >>> 8)

        if ~~~checksum <> crc then
            incomplete ()

        let kind = chunk.Slice(0, 4)

        if kind.SequenceEqual idat then
            compressed.Write(data, pos + 8, count)
        elif kind.SequenceEqual iccp then
            hasIcc <- true

        ended <- kind.SequenceEqual iend

        if ended && count <> 0 then
            incomplete ()

        pos <- pos + count + 12

    compressed.Position <- 0
    use inflater = new ZLibStream(compressed, CompressionMode.Decompress)
    let expected = scanlineBytes info png
    let mutable total = 0L
    let mutable count = inflater.Read(readBuffer, 0, 8192)

    while count > 0 do
        total <- total + int64 count

        if total > expected then
            incomplete ()

        count <- inflater.Read(readBuffer, 0, 8192)

    if total <> expected then
        incomplete ()

    hasIcc

let private checkPng (data: byte[]) info png =
    let pool = ArrayPool<byte>.Shared
    let compressed = pool.Rent data.Length

    try
        let buffer = pool.Rent 8192

        try
            checkPngChunks data compressed buffer info png
        finally
            pool.Return(buffer, clearArray = true)
    finally
        pool.Return(compressed, clearArray = true)

let private checkJpeg (data: byte[]) =
    // Skip length-delimited metadata. Inside entropy scans FF00 is a stuffed data byte.
    let mutable pos = 2
    let mutable hasIcc = false
    let mutable scan = false
    let mutable ended = false

    while not ended do
        if scan then
            pos <- Array.IndexOf(data, 0xffuy, pos)

        if pos < 0 || pos >= data.Length || data[pos] <> 0xffuy then
            incomplete ()

        while pos < data.Length && data[pos] = 0xffuy do
            pos <- pos + 1

        if pos >= data.Length then
            incomplete ()

        let marker = data[pos]
        pos <- pos + 1

        match marker with
        | 0xd9uy -> ended <- true
        | 0uy when scan -> ()
        | m when m >= 0xd0uy && m <= 0xd7uy && scan -> ()
        | 1uy -> ()
        | _ ->
            if data.Length - pos < 2 then
                incomplete ()

            let length = int (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2)))

            if length < 2 || length > data.Length - pos then
                incomplete ()

            if
                marker = 0xe2uy
                && length - 2 >= iccProfile.Length
                && ReadOnlySpan(data, pos + 2, iccProfile.Length).SequenceEqual iccProfile
            then
                hasIcc <- true

            pos <- pos + length
            scan <- marker = 0xdauy

    hasIcc

let load (data: byte[]) (info: ImageInfo) options =
    let declaredIcc, model =
        match info.DecoderState with
        | :? PngInfo as png ->
            let gray = png.ColorType = 0 || png.ColorType = 4
            checkPng data info png, (if gray then ColorModel.Gray else ColorModel.Rgb)
        | _ ->
            let declared =
                match info.Format.MimeType with
                | "image/jpeg" -> checkJpeg data
                | "image/webp" ->
                    data.Length >= 21
                    && ReadOnlySpan(data, 12, 4).SequenceEqual webpExtended
                    && data[20] &&& 0x20uy <> 0uy
                | _ -> false

            declared, info.Frames[0].Format.Model

    if declaredIcc || not info.Metadata.IccProfile.IsEmpty then
        match info.Metadata.EmbeddedColorProfile with
        | null -> raise (InvalidDataException "Invalid embedded ICC profile.")
        | parsed when parsed.Model <> model -> raise (InvalidDataException "Incompatible embedded ICC profile.")
        | _ -> ()

    Image.Load(ReadOnlyMemory data, options)

let private pngPrimaries (xy: Collections.Generic.IReadOnlyList<int>) =
    // System.Numerics uses row vectors. Scale the primary XYZ rows to the source
    // white, then adapt that white to D65 in Bradford cone coordinates.
    let xyz i =
        let x, y = float32 xy[i] / 100000.f, float32 xy[i + 1] / 100000.f
        Vector3(x, y, 1.f - x - y)

    let rows (r: Vector3) (g: Vector3) (b: Vector3) =
        Matrix4x4(r.X, r.Y, r.Z, 0.f, g.X, g.Y, g.Z, 0.f, b.X, b.Y, b.Z, 0.f, 0.f, 0.f, 0.f, 1.f)

    let inverse (m: Matrix4x4) =
        match Matrix4x4.Invert m with
        | true, result -> result
        | _ -> incomplete ()

    let w = xyz 0

    if w.Y <= 0.f then
        incomplete ()

    let white = w / w.Y
    let primaries = rows (xyz 2) (xyz 4) (xyz 6)
    let scales = Vector3.Transform(white, inverse primaries)

    let bradford =
        rows
            (Vector3(0.8951f, -0.7502f, 0.0389f))
            (Vector3(0.2664f, 1.7135f, -0.0685f))
            (Vector3(-0.1614f, 0.0367f, 1.0296f))

    let d65 = Vector3(0.3127f / 0.3290f, 1.f, 0.3583f / 0.3290f)

    let adaptation =
        Vector3.Transform(d65, bradford) / Vector3.Transform(white, bradford)

    let xyzToSrgb =
        rows
            (Vector3(3.24097f, -0.96924f, 0.05563f))
            (Vector3(-1.53738f, 1.87597f, -0.20398f))
            (Vector3(-0.49861f, 0.04156f, 1.05697f))

    let m =
        Matrix4x4.CreateScale(scales)
        * primaries
        * bradford
        * Matrix4x4.CreateScale(adaptation)
        * inverse bradford
        * xyzToSrgb

    ColorMatrix(
        m.M11,
        m.M12,
        m.M13,
        0.f,
        m.M21,
        m.M22,
        m.M23,
        0.f,
        m.M31,
        m.M32,
        m.M33,
        0.f,
        0.f,
        0.f,
        0.f,
        1.f,
        0.f,
        0.f,
        0.f,
        0.f
    )

let srgb (info: ImageInfo) (image: Image) =
    match info.DecoderState with
    | :? PngInfo as png when
        info.Metadata.IccProfile.IsEmpty
        && not png.SrgbIntent.HasValue
        && png.Gamma.HasValue
        ->
        let gamma = float png.Gamma.Value / 100000.
        let rgb = image.ConvertTo(PixelFormat.RgbaF32)

        let rec linearize (source: Image) exponent =
            if exponent = 1. then source
            elif exponent <= 100. then source.Gamma exponent
            else linearize (source.Gamma 100.) (exponent / 100.)

        let linear = linearize rgb gamma

        let corrected =
            match png.Chromaticities with
            | null -> linear
            | xy -> linear.ApplyColorMatrix(pngPrimaries xy)

        corrected
            .AssignProfile(ColorProfile.LinearSrgb)
            .ConvertColor(ColorProfile.Srgb)
            .ConvertTo(PixelFormat(ColorModel.Rgb, image.Format.Sample, image.Format.Alpha))
    | _ when image.ColorProfile = ColorProfile.Srgb -> image
    | _ -> image.ConvertColor ColorProfile.Srgb
