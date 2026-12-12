namespace Galatea.App.Common

open System
open System.Security.Cryptography
open System.Text

/// Strict UTF-8: invalid bytes are an error rather than replacement characters.
module Utf8 =
    let private strict = UTF8Encoding(false, true)

    let byteCount (value: string) = strict.GetByteCount value
    let encode (value: string) = strict.GetBytes value
    let decode (value: byte[]) = strict.GetString value
    let internal decoder () = strict.GetDecoder()
    let internal maxCharCount count = strict.GetMaxCharCount count
    let internal decodeSpan (value: ReadOnlySpan<byte>) = strict.GetString value

/// The lowercase hexadecimal SHA-256 digest of exact bytes. It identifies bytes, not their meaning.
[<Struct>]
type ContentDigest = private ContentDigest of string

module ContentDigest =
    let compute (bytes: byte[]) =
        SHA256.HashData bytes |> Convert.ToHexStringLower |> ContentDigest

    let toText (ContentDigest value) = value

module UnicodeText =

    let prefixUtf8Bytes maximum (text: string) =
        if int64 text.Length * 3L <= maximum then
            text
        else
            text.Substring(0, Galatea.Core.TextBoundary.utf8PrefixLength maximum text)

    let scalarCount (text: string) =
        let mutable count = 0
        let mutable runes = text.EnumerateRunes()

        while runes.MoveNext() do
            count <- count + 1

        count
