namespace Galatea.Runtime

open System
open System.Text.Json
open System.Text.Json.Serialization

module internal Serialization =
    let private options =
        let options =
            JsonSerializerOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)

        options.Converters.Add(JsonFSharpConverter())
        options

    let encode value =
        JsonSerializer.SerializeToUtf8Bytes(value, options)

    let decode<'a> (bytes: byte array) =
        match JsonSerializer.Deserialize(bytes, typeof<'a>, options) with
        | null -> invalidOp "Null stored record."
        | value -> unbox<'a> value
