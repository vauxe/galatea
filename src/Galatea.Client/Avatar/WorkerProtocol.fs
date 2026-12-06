namespace Galatea.Avatar

open System
open System.Buffers
open System.Buffers.Binary
open System.Buffers.Text
open System.IO
open System.Numerics
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Text
open System.Threading
open Galatea.Terminal

[<NoComparison>]
type internal WorkerCamera =
    {
        Description: string
        IsSoftware: bool
        Face: Vector3
        Height: float32
        Bounds: Vector3 array
    }

/// Private, length-prefixed messages. Only one frame request may be outstanding.
module internal WorkerProtocol =
    let initialize = 0uy
    let camera = 1uy
    let frame = 2uy
    let error = 3uy
    let render = 4uy
    let stop = 5uy
    let graphicsFrame = 6uy
    let sixelFrame = 7uy
    let private unavailableFrame = 8uy
    let controlLimit = 65536
    let private requestHeaderSize = 114
    let private scrimSize = 27
    let requestLimit = requestHeaderSize + 16 * scrimSize
    let maximumGraphicsFrameBytes = 8 * 1024 * 1024

    let private sixelPrefix = "\u001bP0;1;0q\""B

    let private pngSignature =
        [| 0x89uy; 0x50uy; 0x4euy; 0x47uy; 0x0duy; 0x0auy; 0x1auy; 0x0auy |]

    let private glyphValidity =
        AvatarGlyphCache(fun codepoint ->
            if codepoint < 0x20 || (codepoint >= 0x7f && codepoint <= 0x9f) then
                false
            else
                let text = Char.ConvertFromUtf32 codepoint
                TextWidth.cluster text 0 text.Length = 1)

    [<Struct; InlineArray(9)>]
    type private PngPrefixBuffer =
        val mutable First: byte

    let private validKittyPng (payload: ReadOnlySpan<byte>) =
        if payload.Length < 12 || not (Base64.IsValid payload) then
            false
        else
            let mutable storage = PngPrefixBuffer()
            let decoded = MemoryMarshal.CreateSpan(&storage.First, 9)

            let status, _, written = Base64.DecodeFromUtf8(payload.Slice(0, 12), decoded)

            status = OperationStatus.Done
            && written >= pngSignature.Length
            && (Span<byte>.op_Implicit(decoded)).StartsWith(pngSignature)

    let write (stream: Stream) kind (body: byte array) (token: CancellationToken) =
        task {
            let total = 5 + body.Length
            let rented = ArrayPool<byte>.Shared.Rent total

            try
                rented[0] <- kind
                BinaryPrimitives.WriteInt32LittleEndian(rented.AsSpan(1, 4), body.Length)
                body.AsSpan().CopyTo(rented.AsSpan(5, body.Length))
                do! stream.WriteAsync(rented.AsMemory(0, total), token)
            finally
                ArrayPool<byte>.Shared.Return rented
        }

    /// The decoder may use the rented body only until it returns.
    let read (stream: Stream) limit (token: CancellationToken) (decode: byte -> ReadOnlyMemory<byte> -> 'T) =
        task {
            let pool = ArrayPool<byte>.Shared
            let header = pool.Rent 5

            try
                do! stream.ReadExactlyAsync(header.AsMemory(0, 5), token)

                let length =
                    BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan<byte>(header, 1, 4))

                if length < 0 || length > limit then
                    raise (InvalidDataException "Avatar worker message exceeds its size limit.")

                let body = pool.Rent length

                try
                    do! stream.ReadExactlyAsync(body.AsMemory(0, length), token)
                    return decode header[0] (ReadOnlyMemory(body, 0, length))
                finally
                    pool.Return body
            finally
                pool.Return header
        }

    let private encode action =
        use stream = new MemoryStream()
        use writer = new BinaryWriter(stream)
        action writer
        stream.ToArray()

    [<Struct; System.Runtime.CompilerServices.IsByRefLike>]
    type private Cursor =
        val mutable private remaining: ReadOnlySpan<byte>
        new(bytes) = { remaining = bytes }

        member this.Take count =
            if count < 0 || count > this.remaining.Length then
                raise (EndOfStreamException())

            let value = this.remaining.Slice(0, count)
            this.remaining <- this.remaining.Slice count
            value

        member this.Byte() = this.Take(1)[0]

        member this.Int32() =
            BinaryPrimitives.ReadInt32LittleEndian(this.Take 4)

        member this.UInt32() =
            BinaryPrimitives.ReadUInt32LittleEndian(this.Take 4)

        member this.Single() =
            let value = BinaryPrimitives.ReadSingleLittleEndian(this.Take 4)

            if not (Single.IsFinite value) then
                raise (InvalidDataException "Nonfinite avatar value.")

            value

        member this.Double() =
            let value = BinaryPrimitives.ReadDoubleLittleEndian(this.Take 8)

            if not (Double.IsFinite value) then
                raise (InvalidDataException "Nonfinite avatar value.")

            value

        member this.Vector3() =
            Vector3(this.Single(), this.Single(), this.Single())

        member this.Choice(values: 'T array) =
            let index = this.Int32()

            if uint index >= uint values.Length then
                raise (InvalidDataException "Invalid avatar scene choice.")

            values[index]

        member this.Finish() =
            if not this.remaining.IsEmpty then
                raise (InvalidDataException "Trailing avatar worker data.")

    let private writeVector (writer: BinaryWriter) (value: Vector3) =
        writer.Write value.X
        writer.Write value.Y
        writer.Write value.Z

    let private compositions =
        [| Composition.Full; Composition.UpperBody; Composition.Close |]

    let private actions = [| Action.Idle; Action.Wave; Action.Nod; Action.Dance |]

    let private presences = [| AvatarPresence.Awake; AvatarPresence.Sleeping |]

    let private expressions =
        [|
            Expression.Neutral
            Expression.Happy
            Expression.Surprise
            Expression.Shy
            Expression.Troubled
        |]

    let private renderModeCode =
        function
        | AvatarRenderMode.Cell CellDisplay.Chars -> 0
        | AvatarRenderMode.Cell CellDisplay.Braille -> 1
        | AvatarRenderMode.Graphics -> 2
        | AvatarRenderMode.Sixel -> 3
        | AvatarRenderMode.Cell CellDisplay.Pixel -> 4

    let private decodeRenderMode =
        function
        | 0 -> AvatarRenderMode.Cell CellDisplay.Chars
        | 1 -> AvatarRenderMode.Cell CellDisplay.Braille
        | 2 -> AvatarRenderMode.Graphics
        | 3 -> AvatarRenderMode.Sixel
        | 4 -> AvatarRenderMode.Cell CellDisplay.Pixel
        | _ -> raise (InvalidDataException "Invalid avatar scene choice.")

    let validDimensions columns rows =
        columns >= 1
        && rows >= 1
        && columns <= 1024
        && rows <= 1024
        && int64 columns * int64 rows <= 262144L

    let dimensions columns rows =
        if not (validDimensions columns rows) then
            raise (InvalidDataException "Invalid avatar frame dimensions.")

        columns * rows * 20

    let graphicsPayloadLimit columns rows =
        maximumGraphicsFrameBytes - dimensions columns rows - 4

    let private compositionCode =
        function
        | Composition.Full -> 0
        | Composition.UpperBody -> 1
        | Composition.Close -> 2

    let private actionCode =
        function
        | Action.Idle -> 0
        | Action.Wave -> 1
        | Action.Nod -> 2
        | Action.Dance -> 3

    let private expressionCode =
        function
        | Expression.Neutral -> 0
        | Expression.Happy -> 1
        | Expression.Surprise -> 2
        | Expression.Shy -> 3
        | Expression.Troubled -> 4

    let private presenceCode =
        function
        | AvatarPresence.Awake -> 0
        | AvatarPresence.Sleeping -> 1

    let private checkScrim columns rows (scrim: GraphicsScrim) =
        if
            scrim.Column < 0
            || scrim.Row < 0
            || scrim.Columns < 1
            || scrim.Rows < 1
            || scrim.Columns > columns - scrim.Column
            || scrim.Rows > rows - scrim.Row
            || not (Double.IsFinite scrim.Amount)
            || scrim.Amount <= 0.
            || scrim.Amount > 1.
        then
            raise (InvalidDataException "Invalid avatar scrim.")

    let private rgb value =
        if value > 0xFFFFFFu then
            raise (InvalidDataException "Invalid avatar stage RGB.")

        value

    let encodeRequest (request: FrameRequest) =
        dimensions request.Columns request.Rows |> ignore

        if
            request.CellPixelWidth < 1
            || request.CellPixelWidth > 128
            || request.CellPixelHeight < 1
            || request.CellPixelHeight > 255
        then
            raise (InvalidDataException "Invalid avatar cell pixel dimensions.")

        if
            not (Single.IsFinite request.State.Fatigue)
            || request.State.Fatigue < 0.f
            || request.State.Fatigue > 1.f
        then
            raise (InvalidDataException "Invalid avatar fatigue.")

        let length = requestHeaderSize + List.length request.Scrims * scrimSize

        if length > requestLimit then
            raise (InvalidDataException "Too many avatar scrims.")

        let buf = Array.zeroCreate<byte> length
        let span = buf.AsSpan()
        let state = request.State
        BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(0, 8), state.Time)
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(8, 4), state.Yaw)
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(12, 4), state.Pitch)
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(16, 4), state.Zoom)
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(20, 4), state.Pan.X)
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(24, 4), state.Pan.Y)
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(28, 4), state.Pan.Z)
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(32, 4), compositionCode state.Composition)
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(36, 4), actionCode state.Action)
        BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(40, 8), state.ActionStart)
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(48, 4), expressionCode state.Expression)
        BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(52, 8), state.SpeakingUntil)
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(60, 4), state.Gaze.X)
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(64, 4), state.Gaze.Y)
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(68, 4), renderModeCode state.Mode)
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(72, 4), request.Columns)
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(76, 4), request.Rows)
        span[80] <- byte request.CellPixelWidth
        span[81] <- byte request.CellPixelHeight
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(82, 4), presenceCode state.Presence)
        BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(86, 8), state.PresenceStart)
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(94, 4), state.PresenceFrom)

        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(98, 4), state.Fatigue)

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(102, 4), if state.Color = StageColor.Mono then 1u else 0u)
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(106, 4), rgb state.BackdropColor)
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(110, 4), rgb state.ForegroundColor)

        let mutable offset = requestHeaderSize

        for scrim in request.Scrims do
            checkScrim request.Columns request.Rows scrim
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), scrim.Column)
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 4, 4), scrim.Row)
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 8, 4), scrim.Columns)
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 12, 4), scrim.Rows)
            let struct (r, g, b) = scrim.Tint
            span[offset + 16] <- r
            span[offset + 17] <- g
            span[offset + 18] <- b
            BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(offset + 19, 8), scrim.Amount)
            offset <- offset + scrimSize

        buf

    let decodeRequest (body: byte array) =
        if body.Length < requestHeaderSize then
            raise (EndOfStreamException())

        if body.Length > requestLimit || (body.Length - requestHeaderSize) % scrimSize <> 0 then
            raise (InvalidDataException "Trailing avatar worker data.")

        let mutable cursor = Cursor(ReadOnlySpan<byte> body)
        let time = cursor.Double()
        let yaw = cursor.Single()
        let pitch = cursor.Single()
        let zoom = cursor.Single()
        let pan = cursor.Vector3()
        let composition = cursor.Choice compositions
        let action = cursor.Choice actions
        let actionStart = cursor.Double()
        let expression = cursor.Choice expressions
        let speakingUntil = cursor.Double()
        let gaze = Vector2(cursor.Single(), cursor.Single())
        let mode = decodeRenderMode (cursor.Int32())
        let columns = cursor.Int32()
        let rows = cursor.Int32()
        let cellPixelWidth = int (cursor.Byte())
        let cellPixelHeight = int (cursor.Byte())
        let presence = cursor.Choice presences
        let presenceStart = cursor.Double()
        let presenceFrom = cursor.Single()
        let fatigue = cursor.Single()

        let color =
            match cursor.UInt32() with
            | 0u -> StageColor.Color
            | 1u -> StageColor.Mono
            | _ -> raise (InvalidDataException "Invalid avatar stage color mode.")

        let state =
            {
                Time = time
                Yaw = yaw
                Pitch = pitch
                Zoom = zoom
                Pan = pan
                Composition = composition
                Action = action
                ActionStart = actionStart
                Presence = presence
                PresenceStart = presenceStart
                PresenceFrom = presenceFrom
                Expression = expression
                SpeakingUntil = speakingUntil
                Fatigue = fatigue
                Gaze = gaze
                Mode = mode
                Color = color
                BackdropColor = rgb (cursor.UInt32())
                ForegroundColor = rgb (cursor.UInt32())
            }

        dimensions columns rows |> ignore

        if
            state.Fatigue < 0.f
            || state.Fatigue > 1.f
            || state.Zoom <= 0.f
            || state.PresenceFrom < 0.f
            || state.PresenceFrom > 1.f
            || cellPixelWidth < 1
            || cellPixelWidth > 128
            || cellPixelHeight < 1
        then
            raise (InvalidDataException "Invalid avatar scene values.")

        let mutable scrims = []

        for _ in 1 .. (body.Length - requestHeaderSize) / scrimSize do
            let scrim =
                {
                    Column = cursor.Int32()
                    Row = cursor.Int32()
                    Columns = cursor.Int32()
                    Rows = cursor.Int32()
                    Tint = struct (cursor.Byte(), cursor.Byte(), cursor.Byte())
                    Amount = cursor.Double()
                }

            checkScrim columns rows scrim
            scrims <- scrim :: scrims

        cursor.Finish()
        state, columns, rows, cellPixelWidth, cellPixelHeight, List.rev scrims

    let encodeCamera (value: WorkerCamera) =
        encode (fun writer ->
            let description = Encoding.UTF8.GetBytes value.Description

            if description.Length > 4096 || value.Bounds.Length <> 8 then
                raise (InvalidDataException "Invalid avatar camera metadata.")

            writer.Write description.Length
            writer.Write description
            writer.Write(if value.IsSoftware then 1uy else 0uy)
            writeVector writer value.Face
            writer.Write value.Height
            value.Bounds |> Array.iter (writeVector writer))

    let decodeCamera (body: byte array) =
        let mutable cursor = Cursor(ReadOnlySpan<byte> body)
        let count = cursor.Int32()

        if count < 0 || count > 4096 then
            raise (InvalidDataException "Invalid avatar description length.")

        let description = Encoding.UTF8.GetString(cursor.Take count)

        let isSoftware =
            match cursor.Byte() with
            | 0uy -> false
            | 1uy -> true
            | _ -> raise (InvalidDataException "Invalid avatar adapter type.")

        let face = cursor.Vector3()
        let height = cursor.Single()
        let bounds = Array.zeroCreate<Vector3> 8

        for index in 0 .. bounds.Length - 1 do
            bounds[index] <- cursor.Vector3()

        cursor.Finish()

        if height <= 0.f then
            raise (InvalidDataException "Invalid avatar height.")

        {
            Description = description
            IsSoftware = isSoftware
            Face = face
            Height = height
            Bounds = bounds
        }

    let private copyCellsLittleEndian (value: CellFrame) (cellBytes: int) (dest: Span<byte>) =
        if BitConverter.IsLittleEndian then
            MemoryMarshal.AsBytes(value.Words).CopyTo(dest)
        else
            for index in 0 .. cellBytes / 4 - 1 do
                BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(index * 4, 4), value.Buffer[index])

    let private graphicsWireKind (format: GraphicsFormat) =
        match format with
        | GraphicsFormat.KittyPng -> graphicsFrame
        | GraphicsFormat.SixelDcs -> sixelFrame

    /// Writes directly from the owned CellFrame buffers.
    let private writeAvailableFrame (stream: Stream) (value: CellFrame) (token: CancellationToken) =
        task {
            let cellBytes = dimensions value.Columns value.Rows
            let payload = value.TryGetGraphicsUtf8()

            let kind, bodyLength =
                match payload with
                | ValueNone -> frame, cellBytes
                | ValueSome(struct (_, length)) ->
                    if length > graphicsPayloadLimit value.Columns value.Rows then
                        raise (InvalidDataException "Avatar graphics frame exceeds its size limit.")

                    graphicsWireKind value.GraphicsFormat, cellBytes + 4 + length

            let total = 5 + bodyLength
            let bytes = ArrayPool<byte>.Shared.Rent total

            try
                bytes[0] <- kind
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1, 4), bodyLength)
                copyCellsLittleEndian value cellBytes (bytes.AsSpan(5, cellBytes))

                match payload with
                | ValueNone -> ()
                | ValueSome(struct (buffer, length)) ->
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(5 + cellBytes, 4), length)
                    buffer.AsSpan(0, length).CopyTo(bytes.AsSpan(9 + cellBytes, length))

                do! stream.WriteAsync(bytes.AsMemory(0, total), token)
            finally
                ArrayPool<byte>.Shared.Return bytes
        }

    let writeFrame stream viewport token =
        match viewport with
        | RenderedViewport.Unavailable -> write stream unavailableFrame Array.empty token
        | RenderedViewport.Frame cells -> writeAvailableFrame stream cells token

    let private decodeAvailableFrame kind columns rows (bytes: ReadOnlyMemory<byte>) =
        let cellBytes = dimensions columns rows

        let graphics =
            if kind = frame then
                if bytes.Length <> cellBytes then
                    raise (InvalidDataException "Avatar frame size does not match its request.")

                None
            elif kind = graphicsFrame || kind = sixelFrame then
                if bytes.Length < cellBytes + 4 || bytes.Length > maximumGraphicsFrameBytes then
                    raise (InvalidDataException "Avatar graphics frame size is invalid.")

                let payloadLen =
                    BinaryPrimitives.ReadInt32LittleEndian(bytes.Span.Slice(cellBytes, 4))

                if payloadLen <= 0 || payloadLen <> bytes.Length - cellBytes - 4 then
                    raise (InvalidDataException "Avatar graphics payload length mismatch.")

                let span = bytes.Span.Slice(cellBytes + 4, payloadLen)

                if kind = graphicsFrame then
                    if not (validKittyPng span) then
                        raise (InvalidDataException "Invalid Kitty PNG payload in avatar graphics frame.")

                    Some GraphicsFormat.KittyPng
                else
                    if
                        payloadLen < sixelPrefix.Length + 3
                        || not (span.StartsWith(ReadOnlySpan<byte> sixelPrefix))
                        || span[payloadLen - 2] <> 0x1buy
                        || span[payloadLen - 1] <> byte '\\'
                        || span
                            .Slice(sixelPrefix.Length, payloadLen - sixelPrefix.Length - 2)
                            .IndexOfAnyExceptInRange(0x20uy, 0x7euy)
                           >= 0
                    then
                        raise (InvalidDataException "Invalid Sixel DCS framing in avatar graphics payload.")

                    Some GraphicsFormat.SixelDcs
            else
                raise (InvalidDataException "Unexpected avatar frame message kind.")

        let result =
            match graphics with
            | Some fmt -> new CellFrame(columns, rows, graphicsFormat = fmt)
            | None -> new CellFrame(columns, rows)

        let buffer = result.Buffer

        try
            if BitConverter.IsLittleEndian then
                MemoryMarshal.Cast<byte, uint32>(bytes.Span.Slice(0, cellBytes)).CopyTo(buffer)
            else
                for index in 0 .. cellBytes / 4 - 1 do
                    buffer[index] <- BinaryPrimitives.ReadUInt32LittleEndian(bytes.Span.Slice(index * 4, 4))

            for offset in 0..5 .. cellBytes / 4 - 1 do
                let codepoint = int buffer[offset]

                if not (Rune.IsValid codepoint) || not (glyphValidity.Get codepoint) then
                    raise (InvalidDataException "Invalid single-cell glyph in avatar frame.")

            if graphics.IsSome then
                let payload = bytes.Span.Slice(cellBytes + 4)
                let retained = ArrayPool<byte>.Shared.Rent payload.Length
                payload.CopyTo(retained.AsSpan())
                result.SetGraphicsUtf8(retained, payload.Length)

            result
        with _ ->
            (result :> IDisposable).Dispose()
            reraise ()

    let decodeFrameWithKind kind columns rows (bytes: ReadOnlyMemory<byte>) =
        if kind = unavailableFrame then
            dimensions columns rows |> ignore

            if not bytes.IsEmpty then
                raise (InvalidDataException "Unexpected payload for an unavailable avatar viewport.")

            RenderedViewport.Unavailable
        else
            RenderedViewport.Frame(decodeAvailableFrame kind columns rows bytes)

    let decodeFrame columns rows (bytes: byte array) =
        decodeAvailableFrame frame columns rows (ReadOnlyMemory bytes)
