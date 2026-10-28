namespace Galatea.Avatar

open System
open System.Buffers.Binary
open System.IO
open System.Numerics
open System.Runtime.InteropServices
open System.Text
open System.Threading

type internal WorkerCamera =
    { Description: string
      Face: Vector3
      Height: float32
      Bounds: Vector3 array }

/// Private, length-prefixed messages. Only one frame request may be outstanding.
module internal WorkerProtocol =
    let initialize = 0uy
    let camera = 1uy
    let frame = 2uy
    let error = 3uy
    let render = 4uy
    let stop = 5uy
    let controlLimit = 65536

    let write (stream: Stream) kind (body: byte array) (token: CancellationToken) =
        task {
            let header = Array.zeroCreate<byte> 5
            header[0] <- kind
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), body.Length)
            do! stream.WriteAsync(header.AsMemory(), token)
            do! stream.WriteAsync(body.AsMemory(), token)
        }

    let read (stream: Stream) limit (token: CancellationToken) =
        task {
            let header = Array.zeroCreate<byte> 5
            do! stream.ReadExactlyAsync(header.AsMemory(), token)

            let length =
                BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan<byte>(header, 1, 4))

            if length < 0 || length > limit then
                raise (InvalidDataException "Avatar worker message exceeds its size limit.")

            let body = Array.zeroCreate<byte> length
            do! stream.ReadExactlyAsync(body.AsMemory(), token)
            return header[0], body
        }

    let private encode action =
        use stream = new MemoryStream()
        use writer = new BinaryWriter(stream)
        action writer
        stream.ToArray()

    let private decode (body: byte array) action =
        use stream = new MemoryStream(body, false)
        use reader = new BinaryReader(stream)
        let value = action reader

        if stream.Position <> stream.Length then
            raise (InvalidDataException "Trailing avatar worker data.")

        value

    let private writeVector (writer: BinaryWriter) (value: Vector3) =
        writer.Write value.X
        writer.Write value.Y
        writer.Write value.Z

    let private single (reader: BinaryReader) =
        let value = reader.ReadSingle()

        if not (Single.IsFinite value) then
            raise (InvalidDataException "Nonfinite avatar value.")

        value

    let private number (reader: BinaryReader) =
        let value = reader.ReadDouble()

        if not (Double.IsFinite value) then
            raise (InvalidDataException "Nonfinite avatar value.")

        value

    let private vector reader =
        Vector3(single reader, single reader, single reader)

    let private compositions =
        [| Composition.Full; Composition.UpperBody; Composition.Close |]

    let private actions = [| Action.Idle; Action.Wave; Action.Nod; Action.Dance |]

    let private expressions =
        [| Expression.Neutral; Expression.Happy; Expression.Surprise; Expression.Shy |]

    let private choice (reader: BinaryReader) values =
        let index = reader.ReadInt32()

        if index < 0 || index >= Array.length values then
            raise (InvalidDataException "Invalid avatar scene choice.")

        values[index]

    let dimensions columns rows =
        if
            columns < 1
            || rows < 1
            || columns > 1024
            || rows > 1024
            || int64 columns * int64 rows > 262144L
        then
            raise (InvalidDataException "Invalid avatar frame dimensions.")

        columns * rows * 20

    let encodeRequest (request: FrameRequest) =
        dimensions request.Columns request.Rows |> ignore

        encode (fun writer ->
            let state = request.State
            writer.Write state.Time
            writer.Write state.Yaw
            writer.Write state.Pitch
            writer.Write state.Zoom
            writeVector writer state.Pan
            writer.Write(Array.findIndex ((=) state.Composition) compositions)
            writer.Write(Array.findIndex ((=) state.Action) actions)
            writer.Write state.ActionStart
            writer.Write(Array.findIndex ((=) state.Expression) expressions)
            writer.Write state.SpeakingUntil
            writer.Write state.Gaze.X
            writer.Write state.Gaze.Y
            writer.Write state.Light
            writer.Write request.Columns
            writer.Write request.Rows)

    let decodeRequest body =
        decode body (fun reader ->
            let state =
                { Time = number reader
                  Yaw = single reader
                  Pitch = single reader
                  Zoom = single reader
                  Pan = vector reader
                  Composition = choice reader compositions
                  Action = choice reader actions
                  ActionStart = number reader
                  Expression = choice reader expressions
                  SpeakingUntil = number reader
                  Gaze = Vector2(single reader, single reader)
                  Light = reader.ReadInt32() }

            let columns, rows = reader.ReadInt32(), reader.ReadInt32()
            dimensions columns rows |> ignore

            if state.Zoom <= 0.f || state.Light < 0 || state.Light > 1 then
                raise (InvalidDataException "Invalid avatar scene values.")

            state, columns, rows)

    let encodeCamera (value: WorkerCamera) =
        encode (fun writer ->
            let description = Encoding.UTF8.GetBytes value.Description

            if description.Length > 4096 || value.Bounds.Length <> 8 then
                raise (InvalidDataException "Invalid avatar camera metadata.")

            writer.Write description.Length
            writer.Write description
            writeVector writer value.Face
            writer.Write value.Height
            value.Bounds |> Array.iter (writeVector writer))

    let decodeCamera body =
        decode body (fun reader ->
            let count = reader.ReadInt32()

            if count < 0 || count > 4096 then
                raise (InvalidDataException "Invalid avatar description length.")

            let bytes = reader.ReadBytes count

            if bytes.Length <> count then
                raise (EndOfStreamException())

            let value =
                { Description = Encoding.UTF8.GetString bytes
                  Face = vector reader
                  Height = single reader
                  Bounds = Array.init 8 (fun _ -> vector reader) }

            if value.Height <= 0.f then
                raise (InvalidDataException "Invalid avatar height.")

            value)

    let encodeFrame (value: CellFrame) =
        let bytes = Array.zeroCreate<byte> (dimensions value.Columns value.Rows)

        if BitConverter.IsLittleEndian then
            MemoryMarshal.AsBytes(value.Words).CopyTo(bytes)
        else
            for index in 0 .. bytes.Length / 4 - 1 do
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * 4, 4), value.Buffer[index])

        bytes

    let decodeFrame columns rows (bytes: byte array) =
        if bytes.Length <> dimensions columns rows then
            raise (InvalidDataException "Avatar frame size does not match its request.")

        let result = new CellFrame(columns, rows)
        let buffer = result.Buffer

        try
            if BitConverter.IsLittleEndian then
                MemoryMarshal.Cast<byte, uint32>(bytes.AsSpan()).CopyTo(buffer)
            else
                for index in 0 .. bytes.Length / 4 - 1 do
                    buffer[index] <- BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * 4, 4))

            for index in 0 .. columns * rows - 1 do
                let offset = index * 5
                let cp = buffer[offset]

                if
                    // The validated atlas admits only independent, one-column Unicode scalars.
                    not (GlyphCatalog.contains cp)
                    || buffer[offset + 1] > 0xffffffu
                    || buffer[offset + 2] > 0xffffffu
                    || buffer[offset + 3] > 255u
                    || not (Single.IsFinite(BitConverter.UInt32BitsToSingle buffer[offset + 4]))
                then
                    raise (InvalidDataException "Invalid avatar cell data.")

            result
        with _ ->
            (result :> IDisposable).Dispose()
            reraise ()
