namespace Galatea.App.Providers

open System
open System.Buffers
open System.Buffers.Text
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess; NoEquality; NoComparison>]
type internal RequestPayload =
    | Object of (string * RequestPayload) list
    | Array of RequestPayload list
    | Text of string
    | Number of int64
    | Boolean of bool
    | Json of JsonElement
    | Image of prefix: string * bytes: byte array

module internal RequestPayload =
    let node = RequestPayload.Object
    let array = RequestPayload.Array
    let text = RequestPayload.Text
    let number = RequestPayload.Number
    let boolean = RequestPayload.Boolean

    let parse (raw: string) = JsonElement.Parse raw

    let private textChunk = 4096
    let private flushThreshold = 16 * 1024

    [<NoComparison>]
    type Segment =
        | JsonBytes of ReadOnlyMemory<byte>
        | EncodeImage of byte array

    // Each memory segment is consumed before advancing the writer.
    let segments payload =
        seq {
            let buffer = ArrayBufferWriter<byte>()
            // A 64-level response schema is nested inside the provider request envelope.
            use writer = new Utf8JsonWriter(buffer, JsonWriterOptions(MaxDepth = 128))

            let flush () =
                writer.Flush()
                JsonBytes buffer.WrittenMemory

            let writeText (value: string) =
                seq {
                    if value.Length <= textChunk then
                        writer.WriteStringValue value
                    else
                        for offset in 0..textChunk .. value.Length - 1 do
                            let count = min textChunk (value.Length - offset)
                            writer.WriteStringValueSegment(value.AsSpan(offset, count), offset + count = value.Length)
                            yield flush ()
                            buffer.ResetWrittenCount()
                }

            let rec write value =
                seq {
                    match value with
                    | RequestPayload.Object fields ->
                        writer.WriteStartObject()

                        for key, field in fields do
                            writer.WritePropertyName key
                            yield! write field

                        writer.WriteEndObject()
                    | RequestPayload.Array items ->
                        writer.WriteStartArray()

                        for item in items do
                            yield! write item

                        writer.WriteEndArray()
                    | RequestPayload.Text value -> yield! writeText value
                    | RequestPayload.Number value -> writer.WriteNumberValue value
                    | RequestPayload.Boolean value -> writer.WriteBooleanValue value
                    | RequestPayload.Json value ->
                        match value.ValueKind with
                        | JsonValueKind.Object ->
                            yield!
                                write (
                                    node
                                        [
                                            for field in value.EnumerateObject() ->
                                                field.Name, RequestPayload.Json field.Value
                                        ]
                                )
                        | JsonValueKind.Array ->
                            yield! write (array [ for item in value.EnumerateArray() -> RequestPayload.Json item ])
                        | JsonValueKind.String -> yield! writeText (nonNull (value.GetString()))
                        | _ -> value.WriteTo writer
                    | RequestPayload.Image(prefix, bytes) ->
                        writer.WriteStringValue prefix
                        writer.Flush()
                        let quoted = buffer.WrittenMemory
                        // Base64 can be inserted before the quote without JSON escaping.
                        yield JsonBytes(quoted.Slice(0, quoted.Length - 1))
                        yield EncodeImage bytes
                        yield JsonBytes(quoted.Slice(quoted.Length - 1))
                        buffer.ResetWrittenCount()

                    if writer.BytesPending + buffer.WrittenCount >= flushThreshold then
                        yield flush ()
                        buffer.ResetWrittenCount()
                }

            yield! write payload

            if writer.BytesPending + buffer.WrittenCount > 0 then
                yield flush ()
        }

    let toJson payload =
        use output = new MemoryStream()

        for segment in segments payload do
            match segment with
            | JsonBytes bytes -> output.Write bytes.Span
            | EncodeImage bytes -> output.Write(Encoding.ASCII.GetBytes(Convert.ToBase64String bytes))

        Encoding.UTF8.GetString(output.GetBuffer(), 0, int output.Length)

type internal RequestContent(payload: RequestPayload) =
    inherit HttpContent()

    let copy (output: Stream) (cancellation: CancellationToken) =
        task {
            let chunkBytes = 12 * 1024

            let buffer =
                lazy (Array.zeroCreate<byte>(Base64.GetMaxEncodedToUtf8Length chunkBytes))

            for segment in RequestPayload.segments payload do
                match segment with
                | RequestPayload.JsonBytes bytes -> do! output.WriteAsync(bytes, cancellation)
                | RequestPayload.EncodeImage bytes ->
                    for offset in 0..chunkBytes .. bytes.Length - 1 do
                        let count = min chunkBytes (bytes.Length - offset)
                        let length = Base64.EncodeToUtf8(bytes.AsSpan(offset, count), buffer.Value.AsSpan())
                        do! output.WriteAsync(buffer.Value.AsMemory(0, length), cancellation)
        }
        :> Task

    override _.SerializeToStreamAsync(output, _: TransportContext | null) = copy output CancellationToken.None
    override _.SerializeToStreamAsync(output, _, cancellation) = copy output cancellation

    override _.TryComputeLength(result: byref<int64>) =
        result <-
            RequestPayload.segments payload
            |> Seq.sumBy (function
                | RequestPayload.JsonBytes bytes -> int64 bytes.Length
                | RequestPayload.EncodeImage bytes -> (int64 bytes.Length + 2L) / 3L * 4L)

        true
