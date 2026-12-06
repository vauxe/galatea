module internal AotGraphics

open System
open System.Buffers.Binary
open System.IO
open System.IO.Compression
open System.Text
open System.Text.RegularExpressions
open AotProcess
open AotTerminal

let writeTriangle path =
    use stream = File.Create path
    use w = new BinaryWriter(stream)

    let text (value: string) =
        let bytes = Encoding.UTF8.GetBytes value
        w.Write bytes.Length
        w.Write bytes

    let floats (values: single list) =
        for value in values do
            w.Write value

    let ints (values: int list) =
        for value in values do
            w.Write value

    w.Write "PMX "B
    w.Write 2.f
    w.Write [| 8uy; 1uy; 0uy; 4uy; 4uy; 4uy; 4uy; 4uy; 4uy |]
    List.iter text [ "triangle"; ""; ""; "" ]
    w.Write 3

    for x, y in [ -1.f, 0.f; 0.f, 2.f; 1.f, 0.f ] do
        floats [ x; y; 0.f; 0.f; 0.f; -1.f; 0.f; 0.f ]
        w.Write 0uy
        w.Write 0
        w.Write 1.f

    ints [ 3; 0; 1; 2; 0; 1 ]
    text "metal"
    text ""
    floats [ 1.f; 1.f; 1.f; 1.f; 1.f; 1.f; 1.f; 32.f; 0.1f; 0.1f; 0.1f ]
    w.Write 1uy
    floats [ 0.f; 0.f; 0.f; 1.f; 1.f ]
    ints [ -1; -1 ]
    w.Write 0uy
    w.Write 0uy
    w.Write -1
    text ""
    ints [ 3; 1 ]
    text "root"
    text ""
    floats [ 0.f; 0.f; 0.f ]
    ints [ -1; 0 ]
    w.Write 0us
    floats [ 0.f; 0.f; 0.f ]
    ints [ 0; 0; 0; 0 ]

let private checkTriangle (scanlines: byte[]) =
    let stride = 1 + 3 * 960

    for y, inside, outside in [ 200, [ 480 ], [ 340; 620 ]; 500, [ 340; 480; 620 ], [ 160; 800 ] ] do
        for row in y - 3 .. y + 3 do
            let start = row * stride
            require (scanlines[start] = 1uy) "Expected PNG Sub filter"
            let rgb = scanlines.AsSpan(start + 1, stride - 1)

            for i in 3 .. rgb.Length - 1 do
                rgb[i] <- rgb[i] + rgb[i - 3]

            for centers, expected, tolerance in [ inside, [| 97; 98; 99 |], 25; outside, [| 22; 26; 29 |], 12 ] do
                for center in centers do
                    for x in center - 3 .. center + 3 do
                        for c in 0..2 do
                            let actual = int rgb[3 * x + c]

                            if abs (actual - expected[c]) > tolerance then
                                failwithf
                                    "Triangle pixel (%d,%d) channel %d: %d, expected %d ± %d"
                                    x
                                    row
                                    c
                                    actual
                                    expected[c]
                                    tolerance

let private checkPng (png: byte[]) =
    require (png[..7] = Convert.FromHexString "89504E470D0A1A0A") "Invalid PNG signature"

    let u32 offset =
        BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4))

    use compressed = new MemoryStream()
    let mutable offset = 8
    let mutable ended = false

    while offset < png.Length do
        let length = Checked.int (u32 offset)
        let tag = Encoding.ASCII.GetString(png, offset + 4, 4)
        let data = png.AsSpan(offset + 8, length)
        let mutable crc = UInt32.MaxValue

        for b in png.AsSpan(offset + 4, length + 4) do
            crc <- crc ^^^ uint b

            for _ in 1..8 do
                crc <- (crc >>> 1) ^^^ (if crc &&& 1u = 0u then 0u else 0xedb88320u)

        require (~~~crc = u32 (offset + length + 8)) $"Bad PNG CRC for {tag}"

        if offset = 8 then
            require
                (tag = "IHDR"
                 && length = 13
                 && u32 16 = 960u
                 && u32 20 = 640u
                 && data.Slice(8).ToArray() = [| 8uy; 2uy; 0uy; 0uy; 0uy |])
                "Expected a 960x640 RGB8 PNG"

        match tag with
        | "IDAT" -> compressed.Write data
        | "IEND" ->
            require (length = 0 && offset + 12 = png.Length) "Invalid PNG end"
            ended <- true
        | _ -> ()

        offset <- offset + length + 12

    require ended "Missing PNG terminator"
    compressed.Position <- 0
    use inflater = new ZLibStream(compressed, CompressionMode.Decompress)
    let pixels = Array.zeroCreate<byte>(640 * (1 + 3 * 960))
    inflater.ReadExactly pixels
    require (inflater.ReadByte() = -1) "Unexpected PNG scanline length"
    checkTriangle pixels

let readFrames token (term: Terminal) =
    task {
        let chunk = Regex(@"\x1b_G([^;\x1b]+);([A-Za-z0-9+/=]+)\x1b\\")
        let payload = StringBuilder()
        let mutable offset = 0

        for frame in 1..2 do
            if frame = 2 then
                // The terminal retains an unchanged image. Request a repaint at the same PTY dimensions.
                if Galatea.Tests.UnixPty.kill (term.Pid, 28) <> 0 then
                    nativeError "SIGWINCH"

            do!
                until token 45. $"Incomplete Kitty PNG frame {frame}" (fun () ->
                    term.Pump()
                    let output = term.Text

                    let start =
                        if payload.Length = 0 then
                            output.IndexOf("\u001b_Ga=T,f=100,", offset, StringComparison.Ordinal)
                        else
                            offset

                    let mutable packet =
                        if start < 0 then
                            Match.Empty
                        else
                            chunk.Match(output, start)

                    let mutable complete = false

                    while packet.Success && not complete do
                        let header = packet.Groups[1].Value

                        if payload.Length = 0 then
                            require
                                (header.StartsWith("a=T,f=100,", StringComparison.Ordinal))
                                $"Unexpected Kitty header: {header}"

                        payload.Append(packet.Groups[2].Value) |> ignore
                        offset <- packet.Index + packet.Length
                        complete <- header.Split(',') |> Array.contains "m=0"

                        if not complete then
                            packet <- packet.NextMatch()

                    if complete then
                        checkPng (Convert.FromBase64String(payload.ToString()))
                        payload.Clear() |> ignore
                        Some()
                    else
                        None)
    }
