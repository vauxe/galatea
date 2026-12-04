namespace Galatea.Agent

open System.Buffers
open System.Text
open System.Text.Json

/// Each value writes one JSON token or container to the caller's writer.
module internal JsonOutput =
    let renderWith options write =
        let buffer = ArrayBufferWriter<byte>()
        use writer = new Utf8JsonWriter(buffer, options)
        write writer
        writer.Flush()
        Encoding.UTF8.GetString(buffer.WrittenSpan)

    let render write = renderWith (JsonWriterOptions()) write

    let text (value: string) (writer: Utf8JsonWriter) = writer.WriteStringValue value
    let boolean (value: bool) (writer: Utf8JsonWriter) = writer.WriteBooleanValue value
    let number (value: int64) (writer: Utf8JsonWriter) = writer.WriteNumberValue value

    let optional write value (writer: Utf8JsonWriter) =
        match value with
        | Some item -> write item writer
        | None -> writer.WriteNullValue()

    let items write values (writer: Utf8JsonWriter) =
        writer.WriteStartArray()

        for value in values do
            write value writer

        writer.WriteEndArray()

    let array values = items id values

    let fields (properties: (string * (Utf8JsonWriter -> unit)) list) (writer: Utf8JsonWriter) =
        writer.WriteStartObject()

        for name, write in properties do
            writer.WritePropertyName name
            write writer

        writer.WriteEndObject()

    let objectText properties = render (fields properties)

    let todoItem title status =
        fields [ "status", text status; "title", text title ]

    let todoArguments values =
        objectText [ "items", items (fun (title, status) -> todoItem title status) values ]

type internal Json =
    static member write(value: string) =
        JsonOutput.render (JsonOutput.text value)

    static member inline read< ^T when ^T: (static member Parse: string * JsonDocumentOptions -> ^T)>(text: string) =
        ((^T): (static member Parse: string * JsonDocumentOptions -> ^T) (text, JsonDocumentOptions()))
