namespace Galatea.Avatar

open System
open System.Buffers
open System.Globalization
open System.Text

/// Adaptive 64-color Sixel encoder and diagnostic decoder with pooled scratch storage.
module internal SixelCodec =
    let private maxPalette = 64

    let inline private clampByte (v: int) =
        if v < 0 then 0uy
        elif v > 255 then 255uy
        else byte v

    // Gentle 4-row vertical micro-dither preserves long horizontal Sixel RLE runs across anime cel flats.
    let private rowDither = [| 0; 1; 0; -1 |]

    let private ensureCapacity (buf: byte array byref) (pos: int) (needed: int) =
        if pos + needed > buf.Length then
            let mutable cap = max 4096 (buf.Length * 2)

            while cap < pos + needed do
                cap <- cap * 2

            let grown = ArrayPool<byte>.Shared.Rent cap
            Buffer.BlockCopy(buf, 0, grown, 0, pos)
            ArrayPool<byte>.Shared.Return buf
            buf <- grown

    let inline private putByte (buf: byte array) (pos: int byref) (value: byte) =
        buf[pos] <- value
        pos <- pos + 1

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

    let inline private putRun (buf: byte array) (pos: int byref) (ch: byte) (runLen: int) =
        if runLen >= 4 then
            buf[pos] <- byte '!'
            pos <- pos + 1
            putInt buf &pos runLen
            buf[pos] <- ch
            pos <- pos + 1
        else
            for _ = 1 to runLen do
                buf[pos] <- ch
                pos <- pos + 1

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

        let boxStart = Array.zeroCreate<int> 256
        let boxLen = Array.zeroCreate<int> 256
        let boxPop = Array.zeroCreate<int> 256
        let boxAxis = Array.zeroCreate<byte> 256
        let boxSpread = Array.zeroCreate<int> 256

        let palPacked = Array.zeroCreate<int> 256
        let palR = Array.zeroCreate<byte> 256
        let palG = Array.zeroCreate<byte> 256
        let palB = Array.zeroCreate<byte> 256

        let seenStamp = Array.zeroCreate<int> 256
        let activeColors = Array.zeroCreate<int> 256
        let minX = Array.zeroCreate<int> 256
        let maxX = Array.zeroCreate<int> 256
        let mutable stamp = 0

        let mutable pixelBins = Array.empty<uint16>
        let mutable planes = Array.empty<byte>
        let mutable x0Tab = Array.empty<int>
        let mutable x1Tab = Array.empty<int>
        let mutable wxTab = Array.empty<int>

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

        member _.EncodeUtf8
            (cellPixelWidth: int)
            (cellPixelHeight: int)
            (srcWidth: int)
            (srcHeight: int)
            (samples: uint32 array)
            =
            if srcWidth < 1 || srcHeight < 1 then
                invalidArg "srcWidth" "Sixel source dimensions must be positive."

            let cols = max 1 (srcWidth / 8)
            let rows = max 1 (srcHeight / 16)
            let reqCw = Math.Clamp(cellPixelWidth, 1, 128)
            let reqCh = Math.Clamp(cellPixelHeight, 1, 255)
            let rawW = cols * reqCw
            let rawH = rows * reqCh
            // Supports 1:1 physical cell-pixel coverage up to 4K UHD (3840x2160 = 8.29M px) without top-left corner shrinkage.
            let maxPixels = 8_388_608L

            let dstW, dstH =
                if int64 rawW * int64 rawH <= maxPixels then
                    rawW, rawH
                else
                    let scale = sqrt (float maxPixels / float (int64 rawW * int64 rawH))
                    max 1 (int (float rawW * scale)), max 1 (int (float rawH * scale))

            let totalPixels = dstW * dstH

            if pixelBins.Length < totalPixels then
                pixelBins <- Array.zeroCreate<uint16> totalPixels

            if planes.Length < 256 * dstW then
                planes <- Array.zeroCreate<byte> (256 * dstW)

            let mutable numBins = 0

            // Pass 1: Fused resample (when cell pixel dimensions differ from 8x16) + vertical dither + 5-5-5 histogram.
            if dstW = srcWidth && dstH = srcHeight then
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
            else
                if x0Tab.Length < dstW then
                    x0Tab <- Array.zeroCreate<int> dstW
                    x1Tab <- Array.zeroCreate<int> dstW
                    wxTab <- Array.zeroCreate<int> dstW

                for x = 0 to dstW - 1 do
                    let srcFx =
                        if dstW = 1 then
                            0
                        else
                            int (((int64 x * 2L + 1L) * int64 srcWidth * 128L) / int64 dstW - 128L)

                    let clamped = Math.Clamp(srcFx, 0, (srcWidth - 1) * 256)
                    let ix = clamped >>> 8
                    x0Tab[x] <- ix * 2
                    x1Tab[x] <- min (srcWidth - 1) (ix + 1) * 2
                    wxTab[x] <- clamped &&& 255

                for y = 0 to dstH - 1 do
                    let srcFy =
                        if dstH = 1 then
                            0
                        else
                            int (((int64 y * 2L + 1L) * int64 srcHeight * 128L) / int64 dstH - 128L)

                    let clampedY = Math.Clamp(srcFy, 0, (srcHeight - 1) * 256)
                    let iy = clampedY >>> 8
                    let wy = clampedY &&& 255
                    let invWy = 256 - wy
                    let row0 = iy * srcWidth * 2
                    let row1 = min (srcHeight - 1) (iy + 1) * srcWidth * 2
                    let d = rowDither[y &&& 3]
                    let dstRow = y * dstW

                    for x = 0 to dstW - 1 do
                        let ox0 = x0Tab[x]
                        let ox1 = x1Tab[x]
                        let wx = wxTab[x]
                        let invWx = 256 - wx
                        let w00 = samples[row0 + ox0]
                        let w10 = samples[row0 + ox1]
                        let w01 = samples[row1 + ox0]
                        let w11 = samples[row1 + ox1]

                        let rTop = int (byte w00) * invWx + int (byte w10) * wx
                        let rBot = int (byte w01) * invWx + int (byte w11) * wx
                        let r = (rTop * invWy + rBot * wy + 32768) >>> 16

                        let gTop = int (byte (w00 >>> 8)) * invWx + int (byte (w10 >>> 8)) * wx
                        let gBot = int (byte (w01 >>> 8)) * invWx + int (byte (w11 >>> 8)) * wx
                        let g = (gTop * invWy + gBot * wy + 32768) >>> 16

                        let bTop = int (byte (w00 >>> 16)) * invWx + int (byte (w10 >>> 16)) * wx
                        let bBot = int (byte (w01 >>> 16)) * invWx + int (byte (w11 >>> 16)) * wx
                        let b = (bTop * invWy + bBot * wy + 32768) >>> 16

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

            if numBins <= maxPalette then
                for i = 0 to numBins - 1 do
                    let bin = nonEmpty[i]
                    let c = int64 counts[bin]
                    let r8 = int ((sumR[bin] + (c >>> 1)) / c)
                    let g8 = int ((sumG[bin] + (c >>> 1)) / c)
                    let b8 = int ((sumB[bin] + (c >>> 1)) / c)
                    let rPct = (r8 * 100 + 127) / 255
                    let gPct = (g8 * 100 + 127) / 255
                    let bPct = (b8 * 100 + 127) / 255
                    let packed = (rPct <<< 16) ||| (gPct <<< 8) ||| bPct
                    let mutable existing = -1
                    let mutable k = 0

                    while k < paletteCount && existing < 0 do
                        if palPacked[k] = packed then
                            existing <- k

                        k <- k + 1

                    let regId =
                        if existing >= 0 then
                            existing
                        else
                            let idx = paletteCount
                            palPacked[idx] <- packed
                            palR[idx] <- byte rPct
                            palG[idx] <- byte gPct
                            palB[idx] <- byte bPct
                            paletteCount <- idx + 1
                            idx

                    lut555[bin] <- byte regId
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

                    let r8 = int ((totR + (totPop >>> 1)) / totPop)
                    let g8 = int ((totG + (totPop >>> 1)) / totPop)
                    let b8 = int ((totB + (totPop >>> 1)) / totPop)
                    let rPct = (r8 * 100 + 127) / 255
                    let gPct = (g8 * 100 + 127) / 255
                    let bPct = (b8 * 100 + 127) / 255
                    let packed = (rPct <<< 16) ||| (gPct <<< 8) ||| bPct
                    let mutable existing = -1
                    let mutable k = 0

                    while k < paletteCount && existing < 0 do
                        if palPacked[k] = packed then
                            existing <- k

                        k <- k + 1

                    let regId =
                        if existing >= 0 then
                            existing
                        else
                            let idx = paletteCount
                            palPacked[idx] <- packed
                            palR[idx] <- byte rPct
                            palG[idx] <- byte gPct
                            palB[idx] <- byte bPct
                            paletteCount <- idx + 1
                            idx

                    for i = s to s + l - 1 do
                        lut555[nonEmpty[i]] <- byte regId

            // Reset only touched histogram bins.
            for i = 0 to numBins - 1 do
                let bin = nonEmpty[i]
                counts[bin] <- 0
                sumR[bin] <- 0L
                sumG[bin] <- 0L
                sumB[bin] <- 0L

            // Pass 3: Sparse active-color band RLE into pooled UTF-8/ASCII buffer.
            let initialCap = max 8192 (totalPixels / 3 + 8192)
            let mutable outBuf = ArrayPool<byte>.Shared.Rent initialCap
            let mutable outPos = 0

            try
                ensureCapacity &outBuf outPos (paletteCount * 20 + 64)

                // DCS 0;1;0 q " 1;1;Ph;Pv (P2=1 keeps unused bottom bits of a partial final band transparent)
                let prefix = "\u001bP0;1;0q\"1;1;"B

                for i = 0 to prefix.Length - 1 do
                    putByte outBuf &outPos prefix[i]

                putInt outBuf &outPos dstW
                putByte outBuf &outPos (byte ';')
                putInt outBuf &outPos dstH

                for c = 0 to paletteCount - 1 do
                    putByte outBuf &outPos (byte '#')
                    putInt outBuf &outPos c
                    putByte outBuf &outPos (byte ';')
                    putByte outBuf &outPos (byte '2')
                    putByte outBuf &outPos (byte ';')
                    putInt outBuf &outPos (int palR[c])
                    putByte outBuf &outPos (byte ';')
                    putInt outBuf &outPos (int palG[c])
                    putByte outBuf &outPos (byte ';')
                    putInt outBuf &outPos (int palB[c])

                let bandCount = (dstH + 5) / 6

                for band = 0 to bandCount - 1 do
                    let yStart = band * 6
                    let rowsInBand = min 6 (dstH - yStart)

                    if stamp = Int32.MaxValue then
                        Array.Clear(seenStamp, 0, 256)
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

                    for ai = 0 to activeCount - 1 do
                        let c = activeColors[ai]
                        let xStart = minX[c]
                        let xEnd = maxX[c]
                        ensureCapacity &outBuf outPos ((xEnd - xStart) + 32)

                        if ai > 0 then
                            putByte outBuf &outPos (byte '$')

                        putByte outBuf &outPos (byte '#')
                        putInt outBuf &outPos c

                        if xStart > 0 then
                            putRun outBuf &outPos (byte '?') xStart

                        let planeOff = c * dstW
                        let mutable curCh = 63uy + planes[planeOff + xStart]
                        let mutable runLen = 1

                        for x = xStart + 1 to xEnd do
                            let nextCh = 63uy + planes[planeOff + x]

                            if nextCh = curCh then
                                runLen <- runLen + 1
                            else
                                putRun outBuf &outPos curCh runLen
                                curCh <- nextCh
                                runLen <- 1

                        putRun outBuf &outPos curCh runLen

                    if band < bandCount - 1 then
                        ensureCapacity &outBuf outPos 4
                        putByte outBuf &outPos (byte '-')

                ensureCapacity &outBuf outPos 4
                putByte outBuf &outPos 0x1buy
                putByte outBuf &outPos (byte '\\')
                struct (outBuf, outPos)
            with _ ->
                ArrayPool<byte>.Shared.Return outBuf
                reraise ()

    /// Decodes a Sixel DCS payload (`ESC P ... q ... ESC \`) into `(width, height, rgb24)` for verification.
    let decode (payload: string) =
        if
            not (payload.StartsWith("\u001bP", StringComparison.Ordinal))
            || not (payload.EndsWith("\u001b\\", StringComparison.Ordinal))
        then
            invalidArg "payload" "Sixel payload must start with DCS and end with ST."

        let qIdx = payload.IndexOf('q', StringComparison.Ordinal)

        if qIdx < 2 then
            invalidArg "payload" "Missing Sixel 'q' introducer."

        let endIdx = payload.Length - 2
        let mutable pos = qIdx + 1

        let readInt () =
            let mutable v = 0

            while pos < endIdx && payload[pos] >= '0' && payload[pos] <= '9' do
                v <- v * 10 + (int payload[pos] - int '0')
                pos <- pos + 1

            v

        if pos >= endIdx || payload[pos] <> '"' then
            invalidArg "payload" "Expected Sixel raster attributes."

        pos <- pos + 1
        let _pan = readInt ()

        if pos < endIdx && payload[pos] = ';' then
            pos <- pos + 1

        let _pad = readInt ()

        if pos < endIdx && payload[pos] = ';' then
            pos <- pos + 1

        let width = readInt ()

        if pos < endIdx && payload[pos] = ';' then
            pos <- pos + 1

        let height = readInt ()

        if width <= 0 || height <= 0 || width > 8192 || height > 8192 then
            invalidArg "payload" "Invalid Sixel raster dimensions."

        let rgb = Array.zeroCreate<byte> (width * height * 3)
        let pal = Array.zeroCreate<byte> (256 * 3)
        let mutable curColor = 0
        let mutable x = 0
        let mutable bandY = 0

        let paintColumn (mask: int) (repeatCount: int) =
            let r = pal[curColor * 3]
            let g = pal[curColor * 3 + 1]
            let b = pal[curColor * 3 + 2]

            for _ = 1 to repeatCount do
                if x < width && mask <> 0 then
                    for dy = 0 to 5 do
                        if (mask &&& (1 <<< dy)) <> 0 && bandY + dy < height then
                            let idx = ((bandY + dy) * width + x) * 3
                            rgb[idx] <- r
                            rgb[idx + 1] <- g
                            rgb[idx + 2] <- b

                x <- x + 1

        while pos < endIdx do
            match payload[pos] with
            | '#' ->
                pos <- pos + 1
                let reg = Math.Clamp(readInt (), 0, 255)

                if pos < endIdx && payload[pos] = ';' then
                    pos <- pos + 1
                    let mode = readInt ()

                    if pos < endIdx && payload[pos] = ';' then
                        pos <- pos + 1

                    let p1 = readInt ()

                    if pos < endIdx && payload[pos] = ';' then
                        pos <- pos + 1

                    let p2 = readInt ()

                    if pos < endIdx && payload[pos] = ';' then
                        pos <- pos + 1

                    let p3 = readInt ()

                    if mode = 2 then
                        pal[reg * 3] <- clampByte ((p1 * 255 + 50) / 100)
                        pal[reg * 3 + 1] <- clampByte ((p2 * 255 + 50) / 100)
                        pal[reg * 3 + 2] <- clampByte ((p3 * 255 + 50) / 100)

                curColor <- reg
            | '!' ->
                pos <- pos + 1
                let count = max 1 (readInt ())

                if pos < endIdx && payload[pos] >= '?' && payload[pos] <= '~' then
                    let mask = int payload[pos] - 63
                    pos <- pos + 1
                    paintColumn mask count
            | '$' ->
                pos <- pos + 1
                x <- 0
            | '-' ->
                pos <- pos + 1
                x <- 0
                bandY <- bandY + 6
            | ch when ch >= '?' && ch <= '~' ->
                pos <- pos + 1
                paintColumn (int ch - 63) 1
            | _ -> pos <- pos + 1

        struct (width, height, rgb)
