namespace Galatea.Core

open System
open System.Text

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type IdentityError =
    | MissingMaterial
    | InvalidMaterial
    | MaterialLimitExceeded
    | InvalidFormat

    member this.Message =
        match this with
        | IdentityError.MissingMaterial -> "An identity requires material."
        | IdentityError.InvalidMaterial -> "Identity material must be valid Unicode."
        | IdentityError.MaterialLimitExceeded -> "Identity material exceeds 8 parts or 1,024 UTF-8 bytes."
        | IdentityError.InvalidFormat -> "The identity has an invalid format."

module private StableIdentity =
    let maximumMaterialParts = 8
    let maximumMaterialUtf8Bytes = 1024
    let private digestLength = 64

    let rec private validateMaterial remainingParts remainingBytes (material: string list) =
        match material with
        | [] -> Ok()
        | _ when remainingParts = 0 -> Error IdentityError.MaterialLimitExceeded
        | value :: tail ->
            if value.Length > remainingBytes then
                Error IdentityError.MaterialLimitExceeded
            else
                try
                    let byteLength = Utf8.byteCount value

                    if byteLength > remainingBytes then
                        Error IdentityError.MaterialLimitExceeded
                    else
                        validateMaterial (remainingParts - 1) (remainingBytes - byteLength) tail
                with :? EncoderFallbackException ->
                    Error IdentityError.InvalidMaterial

    let derive (kind: string) (material: string list) =
        match material with
        | [] -> Error IdentityError.MissingMaterial
        | _ ->
            match validateMaterial maximumMaterialParts maximumMaterialUtf8Bytes material with
            | Error error -> Error error
            | Ok() ->
                let digest =
                    Canonical.encodeFields (kind :: material) |> Utf8.encode |> Sha256.digestBytes

                Ok(kind + "_" + digest)

    let tryParse kind (value: string | null) =
        let prefix = kind + "_"

        match value with
        | null -> Error IdentityError.InvalidFormat
        | value ->
            if
                value.Length <> prefix.Length + digestLength
                || not (value.StartsWith(prefix, StringComparison.Ordinal))
                || not (Sha256.isDigestText (value.Substring prefix.Length))
            then
                Error IdentityError.InvalidFormat
            else
                Ok value

[<Struct>]
type SessionId = private SessionId of string

module SessionId =
    let derive material =
        StableIdentity.derive "session" material |> Result.map SessionId

    /// A root Session's identity derives from its local selector.
    let ofSelector (selector: string) = derive [ "root"; selector ]

    let tryParse value =
        StableIdentity.tryParse "session" value |> Result.map SessionId

    let toText (SessionId value) = value

[<Struct>]
type InputId = private InputId of string

module InputId =
    let derive material =
        StableIdentity.derive "input" material |> Result.map InputId

    let tryParse value =
        StableIdentity.tryParse "input" value |> Result.map InputId

    let toText (InputId value) = value

[<Struct>]
type CallId = private CallId of string

module CallId =
    let derive material =
        StableIdentity.derive "call" material |> Result.map CallId

    let tryParse value =
        StableIdentity.tryParse "call" value |> Result.map CallId

    let toText (CallId value) = value

[<Struct>]
type AttemptId = private AttemptId of string

module AttemptId =
    let derive material =
        StableIdentity.derive "attempt" material |> Result.map AttemptId

    let tryParse value =
        StableIdentity.tryParse "attempt" value |> Result.map AttemptId

    let toText (AttemptId value) = value
