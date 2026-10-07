namespace Galatea.Runtime

open System
open System.Text.Json
open System.Text.Json.Serialization

module internal Serialization =
    let options =
        let options =
            JsonSerializerOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)

        options.Converters.Add(JsonFSharpConverter())
        options

    let encode value =
        JsonSerializer.SerializeToUtf8Bytes(value, options)

    let decode<'a> (bytes: byte array) =
        match JsonSerializer.Deserialize(bytes, typeof<'a>, options) with
        | null -> raise (JsonException "Null stored record.")
        | value -> unbox<'a> value

    /// Cursor text is external input, not a persisted record.
    let decodeCursor<'a> name (value: string) =
        if value.Length > 2048 then
            Dispatch.reject (name + " cursor is too large.")

        try
            Convert.FromBase64String value |> decode<'a>
        with
        | :? FormatException
        | :? JsonException -> Dispatch.reject (name + " cursor is malformed.")

    let withConverter (converter: JsonConverter) =
        let configured = JsonSerializerOptions(options)
        configured.Converters.Insert(0, converter)
        configured
