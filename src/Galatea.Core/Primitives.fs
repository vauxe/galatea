namespace Galatea.Core

open System
open System.Security.Cryptography
open System.Text

module Utf8 =
    let private strict = UTF8Encoding(false, true)

    let byteCount (value: string) = strict.GetByteCount value
    let encode (value: string) = strict.GetBytes value
    let decode (value: byte[]) = strict.GetString value

/// UTC milliseconds since the Unix epoch.
type Instant = Instant of int64

module Instant =
    let tryParseUtc (value: string) =
        match
            DateTimeOffset.TryParseExact(
                value,
                [| "yyyy-MM-dd'T'HH:mm:ss'Z'"; "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'" |],
                Globalization.CultureInfo.InvariantCulture,
                Globalization.DateTimeStyles.AssumeUniversal
                ||| Globalization.DateTimeStyles.AdjustToUniversal
            )
        with
        | true, instant -> Ok(Instant(instant.ToUnixTimeMilliseconds()))
        | _ -> Error "Expected an ISO 8601 UTC instant ending in Z."

module Canonical =
    let encodeFields (values: string list) =
        values
        |> List.map (fun value ->
            Utf8.byteCount(value).ToString(Globalization.CultureInfo.InvariantCulture)
            + ":"
            + value)
        |> String.concat ""

    let encodeOptionalString value =
        match value with
        | None -> encodeFields [ "none" ]
        | Some present -> encodeFields [ "some"; present ]

module internal Sha256 =
    let digestBytes (bytes: byte[]) =
        SHA256.HashData bytes |> Convert.ToHexString |> _.ToLowerInvariant()

    let isDigestText (value: string | null) =
        match value with
        | null -> false
        | value -> value.Length = 64 && not (value.AsSpan().ContainsAnyExcept("0123456789abcdef"))
