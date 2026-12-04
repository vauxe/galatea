module internal Galatea.App.Media.GifValidation

open System
open System.Buffers.Binary
open System.IO

// The decoder fills short GIF scans with transparent pixels. Count LZW output
// indices without expanding the pixels, so an incomplete frame cannot look valid.
let check (bytes: byte[]) =
    let invalid () =
        raise (InvalidDataException "Invalid or incomplete GIF frame.")

    let mutable pos = 6

    let take count =
        if count > bytes.Length - pos then
            invalid ()

        let start = pos
        pos <- pos + count
        start

    let next () = int bytes[take 1]

    let dimension start =
        let n =
            int (BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan<byte>(bytes, start, 2)))

        if n = 0 then
            invalid ()

        n

    let palette packed =
        if packed &&& 128 <> 0 then
            take (3 <<< ((packed &&& 7) + 1)) |> ignore

    let header = take 7
    dimension header |> ignore
    dimension (header + 2) |> ignore
    palette (int bytes[header + 4])
    let lengths = Array.zeroCreate<int> 4096

    let frame () =
        let descriptor = take 9

        let expected =
            int64 (dimension (descriptor + 4)) * int64 (dimension (descriptor + 6))

        if expected > 67_108_864L then
            invalid ()

        palette (int bytes[descriptor + 8])
        let minimum = next ()

        if minimum < 2 || minimum > 8 then
            invalid ()

        let clear = 1 <<< minimum
        let mutable bits, available = 0, 0
        let mutable width, free, previous = minimum + 1, clear + 2, 0
        let mutable count = 0L
        let mutable ended = false
        let mutable block = next ()

        while block <> 0 do
            let start = take block

            for i = start to start + block - 1 do
                if not ended then
                    bits <- bits ||| (int bytes[i] <<< available)
                    available <- available + 8

                    while available >= width && not ended do
                        let code = bits &&& ((1 <<< width) - 1)
                        bits <- bits >>> width
                        available <- available - width

                        if code = clear then
                            width <- minimum + 1
                            free <- clear + 2
                            previous <- 0
                        elif code = clear + 1 then
                            ended <- true
                        else
                            if code > free || (code = free && previous = 0) then
                                invalid ()

                            let length =
                                if code < clear then 1
                                elif code = free then previous + 1
                                else lengths[code]

                            count <- count + int64 length

                            if count > expected then
                                invalid ()

                            if previous <> 0 && free < lengths.Length then
                                lengths[free] <- previous + 1
                                free <- free + 1

                                if free = (1 <<< width) && width < 12 then
                                    width <- width + 1

                            previous <- length

            block <- next ()

        if not ended || count <> expected then
            invalid ()

    let mutable scanning = true

    while scanning do
        match next () with
        | 0x3b -> scanning <- false
        | 0x2c -> frame ()
        | 0x21 ->
            take 1 |> ignore
            let mutable block = next ()

            while block <> 0 do
                take block |> ignore
                block <- next ()
        | _ -> invalid ()
