namespace Galatea.Runtime

open System
open System.Security.Cryptography
open System.Text.Json
open System.Text.Json.Serialization

module internal Codec =

    [<Literal>]
    let encoding = "galatea-fsharp-json-v1"

    let private options =
        let value = JsonSerializerOptions()
        value.UnmappedMemberHandling <- JsonUnmappedMemberHandling.Disallow
        value.Converters.Add(JsonFSharpConverter())
        value

    let encode (value: 'value) =
        JsonSerializer.SerializeToUtf8Bytes(value, options)

    let decode<'value> (bytes: byte[]) =
        try
            Ok(JsonSerializer.Deserialize<'value>(bytes, options))
        with
        | :? JsonException as failure -> Error failure.Message
        | :? NotSupportedException as failure -> Error failure.Message
        | :? ArgumentException as failure -> Error failure.Message

    let digest (bytes: byte[]) =
        SHA256.HashData bytes |> Convert.ToHexString |> _.ToLowerInvariant()
