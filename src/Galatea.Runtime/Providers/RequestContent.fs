namespace Galatea.App.Providers

open System
open System.Buffers
open System.Buffers.Text
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.Json.Serialization
open System.Text.Json.Serialization.Metadata
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common

/// Stored as a typed JSON scalar so rendering and native replay keep their normal JSON structure.
type internal RequestImage = { prefix: string; bytes: byte array }

module internal RequestImage =
    // Every nonfinal chunk ends on a complete base64 quantum.
    let chunkBytes = 12 * 1024

    let encodeChunk (data: byte[]) offset (buffer: byte[]) =
        let count = min chunkBytes (data.Length - offset)
        let _, _, written = Base64.EncodeToUtf8(data.AsSpan(offset, count), buffer.AsSpan())
        buffer.AsMemory(0, written)

    let private info =
        let converter =
            { new JsonConverter<RequestImage>() with
                override _.Read(_, _, _) =
                    invalidOp "Request images are write-only."

                override _.Write(writer, image, _) =
                    let prefix = System.Text.Encoding.UTF8.GetBytes image.prefix
                    writer.WriteStringValueSegment(prefix.AsSpan(), image.bytes.Length = 0)

                    if image.bytes.Length > 0 then
                        let buffer = Array.zeroCreate<byte>(Base64.GetMaxEncodedToUtf8Length chunkBytes)

                        for offset in 0..chunkBytes .. image.bytes.Length - 1 do
                            let encoded = encodeChunk image.bytes offset buffer
                            writer.WriteStringValueSegment(encoded.Span, offset + chunkBytes >= image.bytes.Length)
            }

        JsonMetadataServices.CreateValueInfo<RequestImage>(
            JsonSerializerOptions(TypeInfoResolver = JsonTypeInfoResolver.Combine()),
            converter
        )

    let node prefix data : JsonNode =
        (JsonValue.Create({ prefix = prefix; bytes = data }, info) |> nonNull) :> JsonNode

/// The length pass counts image bytes arithmetically. Sending streams image base64 in 16 KiB
/// chunks and flushes long string values in segments. The writer checks the 16 KiB flush threshold
/// after each node, so a property name written in one piece can exceed it.
type internal RequestContent(body: JsonObject) =
    inherit HttpContent()

    let flushThreshold = 16 * 1024
    let textChunk = 4096

    let encode (json: ReadOnlyMemory<byte> -> Task) (base64: byte[] -> Task) =
        let buffer = ArrayBufferWriter<byte>()
        let writer = new Utf8JsonWriter(buffer, JsonCodec.compact)

        let flush () =
            writer.Flush()
            let bytes = buffer.WrittenMemory
            buffer.ResetWrittenCount()
            json bytes

        let rec write (node: JsonNode | null) =
            task {
                match node with
                | null -> writer.WriteNullValue()
                | :? JsonObject as fields ->
                    writer.WriteStartObject()

                    for field in fields do
                        writer.WritePropertyName field.Key
                        do! write field.Value

                    writer.WriteEndObject()
                | :? JsonArray as items ->
                    writer.WriteStartArray()

                    for item in items do
                        do! write item

                    writer.WriteEndArray()
                | :? JsonValue as value ->
                    match value.TryGetValue<RequestImage>() with
                    | true, NonNull image ->
                        writer.WriteStringValue image.prefix
                        writer.Flush()
                        let quoted = buffer.WrittenMemory
                        // Insert the JSON-safe base64 alphabet immediately before the closing quote.
                        do! json (quoted.Slice(0, quoted.Length - 1))
                        do! base64 image.bytes
                        do! json (quoted.Slice(quoted.Length - 1))
                        buffer.ResetWrittenCount()
                    | _ ->
                        match value.TryGetValue<string>() with
                        | true, NonNull text when text.Length > textChunk ->
                            for offset in 0..textChunk .. text.Length - 1 do
                                let count = min textChunk (text.Length - offset)
                                writer.WriteStringValueSegment(text.AsSpan(offset, count), offset + count = text.Length)
                                do! flush ()
                        | _ -> value.WriteTo writer
                | _ -> invalidOp "Unexpected JSON node."

                if writer.BytesPending + buffer.WrittenCount >= flushThreshold then
                    do! flush ()
            }

        task {
            use _writer = writer
            do! write body
            do! flush ()
        }

    let copy (output: Stream) (cancellation: CancellationToken) =
        let json (bytes: ReadOnlyMemory<byte>) =
            output.WriteAsync(bytes, cancellation).AsTask()

        let buffer =
            Array.zeroCreate<byte>(Base64.GetMaxEncodedToUtf8Length RequestImage.chunkBytes)

        let base64 (bytes: byte[]) =
            task {
                for offset in 0 .. RequestImage.chunkBytes .. bytes.Length - 1 do
                    let encoded = RequestImage.encodeChunk bytes offset buffer
                    do! output.WriteAsync(encoded, cancellation)
            }
            :> Task

        encode json base64 :> Task

    override _.SerializeToStreamAsync(output, _: TransportContext | null) = copy output CancellationToken.None
    override _.SerializeToStreamAsync(output, _, cancellation) = copy output cancellation

    override _.TryComputeLength(result: byref<int64>) =
        let buffer = ArrayBufferWriter<byte>()
        use writer = new Utf8JsonWriter(buffer, JsonCodec.compact)
        let mutable imageBytes = 0L

        let flush () =
            writer.Flush()
            buffer.ResetWrittenCount()

        let rec measure (node: JsonNode | null) =
            match node with
            | null -> writer.WriteNullValue()
            | :? JsonObject as fields ->
                writer.WriteStartObject()

                for field in fields do
                    writer.WritePropertyName field.Key
                    measure field.Value

                writer.WriteEndObject()
            | :? JsonArray as items ->
                writer.WriteStartArray()

                for item in items do
                    measure item

                writer.WriteEndArray()
            | :? JsonValue as value ->
                match value.TryGetValue<RequestImage>() with
                | true, NonNull image ->
                    writer.WriteStringValue image.prefix
                    imageBytes <- imageBytes + (int64 image.bytes.Length + 2L) / 3L * 4L
                    flush ()
                | _ ->
                    match value.TryGetValue<string>() with
                    | true, NonNull text when text.Length > textChunk ->
                        for offset in 0..textChunk .. text.Length - 1 do
                            let count = min textChunk (text.Length - offset)
                            writer.WriteStringValueSegment(text.AsSpan(offset, count), offset + count = text.Length)
                            flush ()
                    | _ -> value.WriteTo writer
            | _ -> invalidOp "Unexpected JSON node."

            if writer.BytesPending + buffer.WrittenCount >= flushThreshold then
                flush ()

        measure body
        writer.Flush()
        result <- writer.BytesCommitted + imageBytes
        true
