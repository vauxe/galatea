namespace Galatea.Avatar

open System
open System.Buffers.Binary
open System.IO
open System.Numerics
open System.Runtime.InteropServices
open System.Text.Json

/// Views borrow the GLB byte array. Sparse overrides never expand to a dense allocation.
module internal Glb =
    let invalid reason =
        raise (InvalidDataException("GLB: " + reason))

    let require condition reason =
        if not condition then
            invalid reason

    let at (items: 'a array) index =
        require (index >= 0 && index < items.Length) "Index out of range."
        items[index]

    let missing (v: JsonElement) =
        v.ValueKind = JsonValueKind.Undefined || v.ValueKind = JsonValueKind.Null

    let prop (key: string) (v: JsonElement) =
        if missing v then
            JsonElement()
        else
            match v.TryGetProperty key with
            | true, value -> value
            | false, _ -> JsonElement()

    let array limit key v =
        let a = prop key v

        if missing a then
            [||]
        else
            require (a.GetArrayLength() <= limit) $"Too many {key}."
            a.EnumerateArray() |> Seq.toArray

    let integer (v: JsonElement) =
        match v.TryGetInt32() with
        | true, n -> n
        | false, _ -> invalid "Expected a 32-bit integer."

    let number (v: JsonElement) =
        let n = v.GetSingle()
        require (Single.IsFinite n) "Expected a finite number."
        n

    let optional read key fallback v =
        let value = prop key v
        if missing value then fallback else read value

    let intProp key fallback v = optional integer key fallback v
    let floatProp key fallback v = optional number key fallback v

    let stringValue (x: JsonElement) =
        match x.GetString() with
        | null -> invalid "Expected a string."
        | value -> value

    let text key fallback v = optional stringValue key fallback v

    let flag key fallback v =
        optional (fun x -> x.GetBoolean()) key fallback v

    let vector count (value: JsonElement) =
        require (value.GetArrayLength() = count) "Unexpected vector length."
        Array.init count (fun i -> number value[i])

    let private size =
        function
        | 5120
        | 5121 -> 1
        | 5122
        | 5123 -> 2
        | 5125
        | 5126 -> 4
        | _ -> invalid "Invalid componentType."

    let private unsigned kind (bytes: ReadOnlySpan<byte>) =
        match kind with
        | 5121 -> int bytes[0]
        | 5123 -> int (BinaryPrimitives.ReadUInt16LittleEndian bytes)
        | 5125 ->
            let n = BinaryPrimitives.ReadInt32LittleEndian bytes
            require (n >= 0) "Index exceeds supported range."
            n
        | _ -> invalid "Expected unsigned index."

    [<NoEquality; NoComparison>]
    type Accessor =
        {
            Count: int
            Kind: int
            Shape: string
            Normalized: bool
            Stride: int
            Bytes: ReadOnlyMemory<byte>
            Sparse: int array
            Values: ReadOnlyMemory<byte>
            ElementSize: int
        }

        member private a.Element i =
            require (i >= 0 && i < a.Count) "Accessor index out of bounds."

            let k =
                if a.Sparse.Length = 0 then
                    -1
                else
                    Array.BinarySearch(a.Sparse, i)

            if k >= 0 then
                a.Values.Span.Slice(k * a.ElementSize, a.ElementSize)
            elif a.Bytes.IsEmpty then
                ReadOnlySpan<byte>.Empty
            else
                a.Bytes.Span.Slice(i * a.Stride, a.ElementSize)

        member a.Index(i, j) =
            let span = a.Element i

            if span.IsEmpty then
                0
            else
                unsigned a.Kind (span.Slice(j * size a.Kind))

        member a.Float(i, j) =
            let span = a.Element i

            if span.IsEmpty then
                0.f
            else
                let data = span.Slice(j * size a.Kind)

                match a.Kind with
                | 5126 ->
                    let n = BinaryPrimitives.ReadSingleLittleEndian data
                    require (Single.IsFinite n) "Non-finite accessor value."
                    n
                | 5120 when a.Normalized -> max -1.f (float32 (sbyte data[0]) / 127.f)
                | 5122 when a.Normalized -> max -1.f (float32 (BinaryPrimitives.ReadInt16LittleEndian data) / 32767.f)
                | 5121 when a.Normalized -> float32 data[0] / 255.f
                | 5123 when a.Normalized -> float32 (BinaryPrimitives.ReadUInt16LittleEndian data) / 65535.f
                | 5120 -> float32 (sbyte data[0])
                | 5121 -> float32 data[0]
                | 5122 -> float32 (BinaryPrimitives.ReadInt16LittleEndian data)
                | 5123 -> float32 (BinaryPrimitives.ReadUInt16LittleEndian data)
                | _ -> invalid "Expected FLOAT or byte/short components."

        member a.Vec3 i =
            Vector3(a.Float(i, 0), a.Float(i, 1), a.Float(i, 2))

    [<NoEquality; NoComparison>]
    type Document =
        {
            Root: JsonElement
            Accessors: Accessor array
            Views: struct (ReadOnlyMemory<byte> * int * int) array
            Images: JsonElement array
            Textures: JsonElement array
        }

        member doc.Accessor index shape =
            let a = at doc.Accessors index
            require (a.Shape = shape) $"Expected {shape} accessor."
            a

        member doc.Image(budget, source) =
            let image = at doc.Images source
            let struct (bytes, _, stride) = at doc.Views (integer (prop "bufferView" image))
            require (stride = 0) "Interleaved image bufferView."
            let mutable segment = ArraySegment<byte>()
            require (MemoryMarshal.TryGetArray(bytes, &segment)) "Invalid image buffer."

            use input =
                new MemoryStream(nonNull segment.Array, segment.Offset, segment.Count, false)

            TextureImage.tryDecode budget 8192 input |> Result.defaultWith invalid

    let document root (bin: ReadOnlyMemory<byte>) =
        require (text "version" "" (prop "asset" root) = "2.0") "Expected glTF 2.0."
        let buffers = array 1 "buffers" root
        let buffer = at buffers 0
        require (missing (prop "uri" buffer)) "External buffer URIs are unsupported."
        let length = intProp "byteLength" -1 buffer
        require (length > 0 && length <= bin.Length && bin.Length - length <= 3) "Invalid BIN length."
        let images = array 10000 "images" root

        for image in images do
            require (missing (prop "uri" image)) "External image URIs are unsupported."

        let views =
            array 100000 "bufferViews" root
            |> Array.map (fun v ->
                let offset = intProp "byteOffset" 0 v
                let n = intProp "byteLength" -1 v
                let stride = intProp "byteStride" 0 v

                require
                    (intProp "buffer" -1 v = 0
                     && offset >= 0
                     && n > 0
                     && int64 offset + int64 n <= int64 length)
                    "Invalid bufferView bounds."

                require (stride >= 0 && stride <= 252 && stride % 4 = 0) "Invalid byteStride."
                struct (bin.Slice(offset, n), offset, stride))

        let block v count elem alignment packed =
            let struct (bytes, start, stride) = at views (integer (prop "bufferView" v))
            let offset = intProp "byteOffset" 0 v
            require (not packed || stride = 0) "Sparse data must be tightly packed."
            let step = if stride = 0 then elem else stride

            let finish =
                Checked.(+) (int64 offset + int64 elem) (Checked.(*) (int64 (count - 1)) (int64 step))

            require
                (offset >= 0
                 && step >= elem
                 && offset % alignment = 0
                 && start % alignment = 0
                 && finish <= int64 bytes.Length)
                "Invalid accessor bounds, stride or alignment."

            bytes.Slice(offset), step

        let mutable sparseBudget = Model.maximumIndices

        let accessor v =
            let count = intProp "count" 0 v
            let kind = intProp "componentType" 0 v
            let shape = text "type" "" v
            let normalized = flag "normalized" false v
            require (not normalized || kind < 5125) "Invalid normalized accessor."

            let components =
                match shape with
                | "SCALAR" -> 1
                | "VEC2" -> 2
                | "VEC3" -> 3
                | "VEC4" -> 4
                | "MAT4" when kind = 5126 -> 16
                | _ -> invalid "Unsupported accessor shape."

            require
                (count > 0
                 && count
                    <= (if components = 1 then
                            Model.maximumIndices
                        else
                            Model.maximumVertices))
                "Accessor count exceeds limits."

            let elem = size kind * components

            let bytes, stride =
                if missing (prop "bufferView" v) then
                    require (intProp "byteOffset" 0 v = 0) "Offset without bufferView."
                    ReadOnlyMemory<byte>.Empty, elem
                else
                    block v count elem (size kind) false

            let sparse = prop "sparse" v

            let indices, values =
                if missing sparse then
                    [||], ReadOnlyMemory<byte>.Empty
                else
                    let n = intProp "count" 0 sparse
                    require (n > 0 && n <= count && n <= sparseBudget) "Invalid sparse count."
                    sparseBudget <- sparseBudget - n
                    let ix = prop "indices" sparse
                    let t = intProp "componentType" 0 ix
                    let src, step = block ix n (size t) (size t) true
                    let data, _ = block (prop "values" sparse) n elem (size kind) true
                    let mutable last = -1

                    Array.init n (fun i ->
                        let x = unsigned t (src.Span.Slice(i * step))
                        require (x > last && x < count) "Invalid sparse index."
                        last <- x
                        x),
                    data

            {
                Count = count
                Kind = kind
                Shape = shape
                Normalized = normalized
                Bytes = bytes
                Stride = stride
                Sparse = indices
                Values = values
                ElementSize = elem
            }

        {
            Root = root
            Views = views
            Images = images
            Textures = array 10000 "textures" root
            Accessors = array 100000 "accessors" root |> Array.map accessor
        }

    let read (bytes: byte array) consume =
        let word i =
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i, 4))

        require
            (bytes.Length >= 12
             && int64 bytes.Length <= Model.maximumFileBytes
             && word 0 = 0x46546c67
             && word 4 = 2
             && word 8 = bytes.Length)
            "Invalid GLB 2.0 header."

        let mutable offset = 12

        let chunk kind =
            require (offset <= bytes.Length - 8 && word (offset + 4) = kind) "Missing or unexpected chunk."
            let n = word offset
            offset <- offset + 8
            require (n > 0 && n % 4 = 0 && int64 offset + int64 n <= int64 bytes.Length) "Invalid chunk length."
            let data = ReadOnlyMemory(bytes, offset, n)
            offset <- offset + n
            data

        let json = chunk 0x4e4f534a

        let bin =
            if offset = bytes.Length then
                ReadOnlyMemory<byte>.Empty
            else
                chunk 0x004e4942

        require (offset = bytes.Length) "Unexpected trailing data."

        try
            use doc = JsonDocument.Parse json
            consume doc.RootElement bin
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? FormatException
        | :? OverflowException as error -> raise (InvalidDataException("Invalid glTF data: " + error.Message, error))
