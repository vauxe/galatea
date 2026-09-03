namespace Galatea.Core

open System
open System.Security.Cryptography
open System.Text

module Utf8 =
    let private strict = UTF8Encoding(false, true)

    let byteCount (value: string) = strict.GetByteCount value
    let encode (value: string) = strict.GetBytes value
    let decode (value: byte[]) = strict.GetString value

type Instant = Instant of int64

module Canonical =
    let fields (values: string list) =
        values
        |> List.map (fun value ->
            Utf8.byteCount(value).ToString(Globalization.CultureInfo.InvariantCulture)
            + ":"
            + value)
        |> String.concat ""

    let optional value =
        match value with
        | None -> fields [ "none" ]
        | Some present -> fields [ "some"; present ]

module internal ContentAddress =
    let digestBytes (bytes: byte[]) =
        SHA256.HashData bytes |> Convert.ToHexString |> _.ToLowerInvariant()

    let isDigestText (value: string | null) =
        match value with
        | null -> false
        | value -> value.Length = 64 && not (value.AsSpan().ContainsAnyExcept("0123456789abcdef"))
