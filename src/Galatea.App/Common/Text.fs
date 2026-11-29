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

module internal TextBoundary =
    let prefix limit (text: string) =
        let length = min limit text.Length

        let length =
            if length > 0 && Char.IsHighSurrogate text[length - 1] then
                length - 1
            else
                length

        text.Substring(0, length)
