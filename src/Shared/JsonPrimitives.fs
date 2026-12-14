module internal Galatea.Engine.JsonPrimitives

open System
open System.Buffers
open System.Text.Json

let invalid message = raise (JsonException message)

let writeBytes (write: Utf8JsonWriter -> unit) =
    let buffer = ArrayBufferWriter<byte>()
    use writer = new Utf8JsonWriter(buffer)
    writer.WriteStartObject()
    write writer
    writer.WriteEndObject()
    writer.Flush()
    buffer.WrittenSpan.ToArray()

let str (w: Utf8JsonWriter) (name: string) (value: string) = w.WriteString(name, value)
let number (w: Utf8JsonWriter) (name: string) (value: int64) = w.WriteNumber(name, value)
let flag (w: Utf8JsonWriter) (name: string) (value: bool) = w.WriteBoolean(name, value)
let optStr w name value = Option.iter (str w name) value

let fields (w: Utf8JsonWriter) (name: string) write =
    w.WriteStartObject(name)
    write w
    w.WriteEndObject()

let objects (w: Utf8JsonWriter) (name: string) values write =
    w.WriteStartArray(name)

    for value in values do
        w.WriteStartObject()
        write w value
        w.WriteEndObject()

    w.WriteEndArray()

let strings (w: Utf8JsonWriter) (name: string) (values: string list) =
    w.WriteStartArray(name)

    for value in values do
        w.WriteStringValue(value)

    w.WriteEndArray()

let parseObject (bytes: ReadOnlyMemory<byte>) decode =
    try
        use doc =
            JsonDocument.Parse(bytes, JsonDocumentOptions(AllowDuplicateProperties = false))

        if doc.RootElement.ValueKind <> JsonValueKind.Object then
            invalid "Expected a JSON object."

        Ok(decode doc.RootElement)
    with
    | :? JsonException
    | :? FormatException
    | :? InvalidOperationException as ex -> Error ex.Message

let tryGetProperty (name: string) (element: JsonElement) =
    match element.TryGetProperty name with
    | true, value when value.ValueKind <> JsonValueKind.Null -> Some value
    | _ -> None

let required name value =
    value |> Option.defaultWith (fun () -> invalid $"Missing '{name}'.")

let property name element =
    tryGetProperty name element |> required name

let asString (value: JsonElement) =
    match value.GetString() with
    | null -> invalid "Expected a string."
    | text -> text

let tryGetString name element =
    tryGetProperty name element |> Option.map asString

let tryGetInt64 name element =
    tryGetProperty name element |> Option.map _.GetInt64()

let tryGetBool name element =
    tryGetProperty name element |> Option.map _.GetBoolean()

let getString name element =
    tryGetString name element |> required name

let getInt64 name element =
    tryGetInt64 name element |> required name

let getBool name element =
    tryGetBool name element |> required name

let items decode (element: JsonElement) =
    [ for item in element.EnumerateArray() -> decode item ]

let getList name decode element = property name element |> items decode

let listOrEmpty name decode element =
    match tryGetProperty name element with
    | Some value -> items decode value
    | None -> []

// Check an encoded record before admitting it to the line-oriented log.
let validateLine (bytes: byte[]) =
    if bytes.AsSpan().IndexOfAny(10uy, 13uy, 0uy) >= 0 then
        invalid "Invalid JSONL delimiter."

    let mutable reader = Utf8JsonReader(ReadOnlySpan bytes)

    if not (reader.Read()) || reader.TokenType <> JsonTokenType.StartObject then
        invalid "Expected JSONL object."

    reader.Skip()

    if reader.Read() then
        invalid "Expected one JSONL object."
