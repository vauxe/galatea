namespace Galatea.Avatar

open System
open System.Buffers
open System.Globalization
open System.Text

/// Adaptive 64-color Sixel encoder with pooled scratch storage.
module internal SixelCodec =
    let private maxPalette = 64

    let inline private clampByte (v: int) =
        if v < 0 then 0uy
        elif v > 255 then 255uy
        else byte v

    // Gentle 4-row vertical micro-dither preserves long horizontal Sixel RLE runs across anime cel flats.
    let private header = "\u001bP0;1;0q\"1;1;"B

    let private rowDither = [| 0; 1; 0; -1 |]

    let private putInt (buf: byte array) (pos: int byref) (value: int) =
        if value < 10 then
            buf[pos] <- byte (int '0' + value)
            pos <- pos + 1
        elif value < 100 then
            let tens = value / 10
            buf[pos] <- byte (int '0' + tens)
            buf[pos + 1] <- byte (int '0' + (value - tens * 10))
            pos <- pos + 2
        elif value < 1000 then
            let hundreds = value / 100
            let rem = value - hundreds * 100
            let tens = rem / 10
            buf[pos] <- byte (int '0' + hundreds)
            buf[pos + 1] <- byte (int '0' + tens)
            buf[pos + 2] <- byte (int '0' + (rem - tens * 10))
            pos <- pos + 3
        else
            let mutable written = 0

            value.TryFormat(buf.AsSpan(pos), &written, ReadOnlySpan<char>.Empty, CultureInfo.InvariantCulture)
            |> ignore

            pos <- pos + written

    let private digits value =
        if value < 10 then 1
        elif value < 100 then 2
        elif value < 1000 then 3
        elif value < 10000 then 4
        elif value < 100000 then 5
        elif value < 1000000 then 6
        else 7

    type private Output(limit, initialCapacity) =
        let mutable buffer = ArrayPool<byte>.Shared.Rent(min limit initialCapacity)
        let mutable position = 0
        let mutable fits = true

        let reserve count =
            if count > limit - position then
                fits <- false
            elif fits && position + count > buffer.Length then
                let grown =
                    ArrayPool<byte>.Shared.Rent(min limit (max (position + count) (buffer.Length * 2)))

                Buffer.BlockCopy(buffer, 0, grown, 0, position)
                ArrayPool<byte>.Shared.Return buffer
                buffer <- grown

            fits

        member _.Fits = fits

        member _.Byte value =
            if reserve 1 then
                buffer[position] <- value
                position <- position + 1

        member _.Number value =
            if reserve (digits value) then
                putInt buffer &position value

        member _.Run(ch, length) =
            if length >= 4 then
                if reserve (digits length + 2) then
                    buffer[position] <- byte '!'
                    position <- position + 1
                    putInt buffer &position length
                    buffer[position] <- ch
                    position <- position + 1
            elif reserve length then
                buffer.AsSpan(position, length).Fill ch
                position <- position + length

        member _.Take() =
            if fits then
                let value = ValueSome(struct (buffer, position))
                buffer <- Array.empty
                value
            else
                ValueNone

        interface IDisposable with
            member _.Dispose() =
                if buffer.Length > 0 then
                    ArrayPool<byte>.Shared.Return buffer

    type Encoder() =
        let counts = Array.zeroCreate<int> 32768
        let sumR = Array.zeroCreate<int64> 32768
        let sumG = Array.zeroCreate<int64> 32768
        let sumB = Array.zeroCreate<int64> 32768
        let nonEmpty = Array.zeroCreate<int> 32768
        let scratchBins = Array.zeroCreate<int> 32768
        let bucketCounts = Array.zeroCreate<int> 32
        let bucketOffsets = Array.zeroCreate<int> 32
        let lut555 = Array.zeroCreate<byte> 32768

        let boxStart = Array.zeroCreate<int> maxPalette
        let boxLen = Array.zeroCreate<int> maxPalette
        let boxPop = Array.zeroCreate<int> maxPalette
        let boxAxis = Array.zeroCreate<byte> maxPalette
        let boxSpread = Array.zeroCreate<int> maxPalette

        let palPacked = Array.zeroCreate<int> maxPalette

        let seenStamp = Array.zeroCreate<int> maxPalette
        let activeColors = Array.zeroCreate<int> maxPalette
        let minX = Array.zeroCreate<int> maxPalette
        let maxX = Array.zeroCreate<int> maxPalette
        let mutable stamp = 0

        let mutable pixelBins = Array.empty<uint16>
        let mutable planes = Array.empty<byte>

        let analyzeBox (idx: int) (startIdx: int) (length: int) =
            boxStart[idx] <- startIdx
            boxLen[idx] <- length
            let mutable pop = 0
            let mutable rMin, rMax = 31, 0
            let mutable gMin, gMax = 31, 0
            let mutable bMin, bMax = 31, 0

            for i = startIdx to startIdx + length - 1 do
                let bin = nonEmpty[i]
                pop <- pop + counts[bin]
                let r5 = (bin >>> 10) &&& 31
                let g5 = (bin >>> 5) &&& 31
                let b5 = bin &&& 31

                if r5 < rMin then
                    rMin <- r5

                if r5 > rMax then
                    rMax <- r5

                if g5 < gMin then
                    gMin <- g5

                if g5 > gMax then
                    gMax <- g5

                if b5 < bMin then
                    bMin <- b5

                if b5 > bMax then
                    bMax <- b5

            boxPop[idx] <- pop
            let dr = (rMax - rMin) * 3
            let dg = (gMax - gMin) * 4
            let db = (bMax - bMin) * 2

            if dg >= dr && dg >= db then
                boxAxis[idx] <- 1uy
                boxSpread[idx] <- dg
            elif dr >= db then
                boxAxis[idx] <- 0uy
                boxSpread[idx] <- dr
            else
                boxAxis[idx] <- 2uy
                boxSpread[idx] <- db

        /// Encodes samples at their own size; callers supply pixels already sized to the terminal cells.
        member _.EncodeUtf8 limit (srcWidth: int) (srcHeight: int) (samples: uint32 array) =
            if srcWidth < 1 || srcHeight < 1 || int64 srcWidth * int64 srcHeight > 8_388_608L then
                invalidArg "srcWidth" "Sixel source dimensions must be positive and at most 8,388,608 pixels."

            let dstW, dstH = srcWidth, srcHeight
            let totalPixels = dstW * dstH

            if pixelBins.Length < totalPixels then
                pixelBins <- Array.zeroCreate<uint16> totalPixels

            let mutable numBins = 0

            // Pass 1: vertical dither + 5-5-5 histogram.
            for y = 0 to dstH - 1 do
                let d = rowDither[y &&& 3]
                let srcRow = y * srcWidth * 2
                let dstRow = y * dstW

                for x = 0 to dstW - 1 do
                    let word = samples[srcRow + x * 2]
                    let r = int (byte word)
                    let g = int (byte (word >>> 8))
                    let b = int (byte (word >>> 16))
                    let r5 = int (clampByte (r + d)) >>> 3
                    let g5 = int (clampByte (g + d)) >>> 3
                    let b5 = int (clampByte (b + d)) >>> 3
                    let bin = (r5 <<< 10) ||| (g5 <<< 5) ||| b5

                    if counts[bin] = 0 then
                        nonEmpty[numBins] <- bin
                        numBins <- numBins + 1

                    counts[bin] <- counts[bin] + 1
                    sumR[bin] <- sumR[bin] + int64 r
                    sumG[bin] <- sumG[bin] + int64 g
                    sumB[bin] <- sumB[bin] + int64 b
                    pixelBins[dstRow + x] <- uint16 bin

            // Pass 2: Hybrid population/spread 64-box median cut + deduplicated Sixel percentage registers.
            let mutable paletteCount = 0

            let register population red green blue =
                let percent sum =
                    let average = int ((sum + (population >>> 1)) / population)
                    (average * 100 + 127) / 255

                let packed = (percent red <<< 16) ||| (percent green <<< 8) ||| percent blue
                let existing = Array.IndexOf(palPacked, packed, 0, paletteCount)

                if existing >= 0 then
                    byte existing
                else
                    let index = paletteCount
                    palPacked[index] <- packed
                    paletteCount <- index + 1
                    byte index

            if numBins <= maxPalette then
                for i = 0 to numBins - 1 do
                    let bin = nonEmpty[i]
                    lut555[bin] <- register (int64 counts[bin]) sumR[bin] sumG[bin] sumB[bin]
            else
                let mutable boxCount = 1
                analyzeBox 0 0 numBins
                let mutable canSplit = true

                while boxCount < maxPalette && canSplit do
                    let mutable bestBox = -1
                    let mutable bestScore = -1.0
                    let useDetailWeight = boxCount >= (maxPalette / 2)

                    for b = 0 to boxCount - 1 do
                        if boxLen[b] > 1 && boxSpread[b] > 0 then
                            let score =
                                if useDetailWeight then
                                    sqrt (float boxPop[b]) * float boxSpread[b]
                                else
                                    float boxPop[b] * float boxSpread[b]

                            if score > bestScore then
                                bestScore <- score
                                bestBox <- b

                    if bestBox < 0 then
                        canSplit <- false
                    else
                        let s = boxStart[bestBox]
                        let l = boxLen[bestBox]

                        let shift =
                            match boxAxis[bestBox] with
                            | 0uy -> 10
                            | 1uy -> 5
                            | _ -> 0

                        // O(L) 32-bucket counting sort along the chosen 5-bit channel axis.
                        Array.Clear(bucketCounts, 0, 32)

                        for i = s to s + l - 1 do
                            let ch = (nonEmpty[i] >>> shift) &&& 31
                            bucketCounts[ch] <- bucketCounts[ch] + 1

                        let mutable running = s

                        for ch = 0 to 31 do
                            bucketOffsets[ch] <- running
                            running <- running + bucketCounts[ch]

                        for i = s to s + l - 1 do
                            let bin = nonEmpty[i]
                            let ch = (bin >>> shift) &&& 31
                            let dst = bucketOffsets[ch]
                            scratchBins[dst] <- bin
                            bucketOffsets[ch] <- dst + 1

                        Array.Copy(scratchBins, s, nonEmpty, s, l)

                        let halfPop = boxPop[bestBox] / 2
                        let mutable acc = 0
                        let mutable splitAt = s

                        while splitAt < s + l - 2 && acc + counts[nonEmpty[splitAt]] <= halfPop do
                            acc <- acc + counts[nonEmpty[splitAt]]
                            splitAt <- splitAt + 1

                        let leftLen = splitAt - s + 1
                        let rightStart = splitAt + 1
                        let rightLen = l - leftLen
                        analyzeBox bestBox s leftLen
                        analyzeBox boxCount rightStart rightLen
                        boxCount <- boxCount + 1

                for b = 0 to boxCount - 1 do
                    let s = boxStart[b]
                    let l = boxLen[b]
                    let mutable totPop = 0L
                    let mutable totR = 0L
                    let mutable totG = 0L
                    let mutable totB = 0L

                    for i = s to s + l - 1 do
                        let bin = nonEmpty[i]
                        totPop <- totPop + int64 counts[bin]
                        totR <- totR + sumR[bin]
                        totG <- totG + sumG[bin]
                        totB <- totB + sumB[bin]

                    let regId = register totPop totR totG totB

                    for i = s to s + l - 1 do
                        lut555[nonEmpty[i]] <- regId

            // Reset only touched histogram bins.
            for i = 0 to numBins - 1 do
                let bin = nonEmpty[i]
                counts[bin] <- 0
                sumR[bin] <- 0L
                sumG[bin] <- 0L
                sumB[bin] <- 0L

            // Pass 3: Sparse active-color band RLE into pooled UTF-8/ASCII buffer.
            if planes.Length < paletteCount * dstW then
                planes <- Array.zeroCreate<byte>(paletteCount * dstW)

            use output = new Output(limit, max 8192 (totalPixels / 3 + 8192))

            // DCS 0;1;0 q " 1;1;Ph;Pv (P2=1 keeps unused bottom bits of a partial final band transparent)
            for value in header do
                output.Byte value

            output.Number dstW
            output.Byte(byte ';')
            output.Number dstH

            for c = 0 to paletteCount - 1 do
                output.Byte(byte '#')
                output.Number c
                output.Byte(byte ';')
                output.Byte(byte '2')
                output.Byte(byte ';')
                output.Number(palPacked[c] >>> 16)
                output.Byte(byte ';')
                output.Number((palPacked[c] >>> 8) &&& 255)
                output.Byte(byte ';')
                output.Number(palPacked[c] &&& 255)

            let bandCount = (dstH + 5) / 6
            let mutable band = 0

            while band < bandCount && output.Fits do
                let yStart = band * 6
                let rowsInBand = min 6 (dstH - yStart)

                if stamp = Int32.MaxValue then
                    Array.Clear(seenStamp)
                    stamp <- 1
                else
                    stamp <- stamp + 1

                let curStamp = stamp
                let mutable activeCount = 0

                for dy = 0 to rowsInBand - 1 do
                    let bit = 1uy <<< dy
                    let rowBase = (yStart + dy) * dstW

                    for x = 0 to dstW - 1 do
                        let c = int lut555[int pixelBins[rowBase + x]]

                        if seenStamp[c] <> curStamp then
                            seenStamp[c] <- curStamp
                            activeColors[activeCount] <- c
                            activeCount <- activeCount + 1
                            Array.Clear(planes, c * dstW, dstW)
                            minX[c] <- x
                            maxX[c] <- x
                        else
                            if x < minX[c] then
                                minX[c] <- x

                            if x > maxX[c] then
                                maxX[c] <- x

                        let pIdx = c * dstW + x
                        planes[pIdx] <- planes[pIdx] ||| bit

                Array.Sort(activeColors, 0, activeCount)
                let mutable ai = 0

                while ai < activeCount && output.Fits do
                    let c = activeColors[ai]
                    let xStart = minX[c]
                    let xEnd = maxX[c]

                    if ai > 0 then
                        output.Byte(byte '$')

                    output.Byte(byte '#')
                    output.Number c

                    if xStart > 0 then
                        output.Run(byte '?', xStart)

                    let planeOff = c * dstW
                    let mutable curCh = 63uy + planes[planeOff + xStart]
                    let mutable runLen = 1
                    let mutable x = xStart + 1

                    while x <= xEnd && output.Fits do
                        let nextCh = 63uy + planes[planeOff + x]

                        if nextCh = curCh then
                            runLen <- runLen + 1
                        else
                            output.Run(curCh, runLen)
                            curCh <- nextCh
                            runLen <- 1

                        x <- x + 1

                    output.Run(curCh, runLen)
                    ai <- ai + 1

                if band < bandCount - 1 then
                    output.Byte(byte '-')

                band <- band + 1

            output.Byte 0x1buy
            output.Byte(byte '\\')
            output.Take()
