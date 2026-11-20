namespace Galatea.App

open System
open System.Security.Cryptography
open System.Text

/// Strict UTF-8: invalid bytes are an error rather than replacement characters.
module Utf8 =
    let private strict = UTF8Encoding(false, true)

    let byteCount (value: string) = strict.GetByteCount value
    let encode (value: string) = strict.GetBytes value
    let decode (value: byte[]) = strict.GetString value

/// Length-prefixed concatenation, so distinct field lists never encode to the same text.
module Canonical =
    let encodeFields (values: string list) =
        values
        |> List.map (fun value ->
            Utf8.byteCount(value).ToString(Globalization.CultureInfo.InvariantCulture)
            + ":"
            + value)
        |> String.concat ""

/// The lowercase hexadecimal SHA-256 digest of exact bytes. It identifies bytes, not their meaning.
[<Struct>]
type ContentDigest = private ContentDigest of string

module ContentDigest =
    let compute (bytes: byte[]) =
        SHA256.HashData bytes |> Convert.ToHexStringLower |> ContentDigest

    let tryParse (value: string | null) =
        match Option.ofObj value with
        | Some value when value.Length = 64 && not (value.AsSpan().ContainsAnyExcept("0123456789abcdef")) ->
            Ok(ContentDigest value)
        | _ -> Error "A content digest is 64 lowercase hexadecimal characters."

    let toText (ContentDigest value) = value

/// How much detail an image keeps when it is prepared for a model.
[<RequireQualifiedAccess>]
type ImageDetail =
    | High
    | Original

/// What a model accepts: only high detail, a choice per image, or original detail.
[<RequireQualifiedAccess>]
type ImageDetailPolicy =
    | HighOnly
    | PerImage
    | Original

module ImageDetailPolicy =
    let resolve policy requested =
        match policy with
        | ImageDetailPolicy.HighOnly -> ImageDetail.High
        | ImageDetailPolicy.PerImage -> requested
        | ImageDetailPolicy.Original -> ImageDetail.Original

/// Whether a provider request may have reached the provider. Only requests that did not start are retried.
[<RequireQualifiedAccess>]
type ExecutionEvidence =
    | NotStarted
    | Started
    | Unknown

[<RequireQualifiedAccess>]
type ProviderFaultKind =
    | Authentication
    | Permission
    | Quota
    | RateLimit
    | ContextLimit
    | RequestTooLarge
    | Unavailable
    | InvalidRequest
    | InvalidResponse
    | Transport
    | Unknown

/// A classified failure of a provider or credential service, with the native details needed for diagnosis.
type ProviderFault =
    { kind: ProviderFaultKind
      status: int option
      code: string option
      errorType: string option
      parameter: string option
      requestId: string option
      retryAfter: TimeSpan option }

module ProviderFault =
    let create kind =
        { kind = kind
          status = None
          code = None
          errorType = None
          parameter = None
          requestId = None
          retryAfter = None }
