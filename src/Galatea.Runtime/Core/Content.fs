namespace Galatea.Core

open System
open System.Text

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type ContentLimit =
    | TextUtf8Bytes
    | Parts
    | InlineUtf8Bytes
    | ReferencedBytes
    | PreviewUtf8Bytes

    member this.Message =
        match this with
        | ContentLimit.TextUtf8Bytes -> "text size"
        | ContentLimit.Parts -> "part count"
        | ContentLimit.InlineUtf8Bytes -> "inline text size"
        | ContentLimit.ReferencedBytes -> "referenced content size"
        | ContentLimit.PreviewUtf8Bytes -> "preview size"

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type ContentError =
    | InvalidDigest
    | MissingText
    | InvalidText
    | InvalidMediaType
    | NegativeByteLength
    | EmptyContent
    | InvalidLimit of ContentLimit
    | LimitExceeded of ContentLimit

    member this.Message =
        match this with
        | ContentError.InvalidDigest -> "A content digest must be 64 lowercase hexadecimal characters."
        | ContentError.MissingText -> "Text is missing."
        | ContentError.InvalidText -> "Text must be valid Unicode."
        | ContentError.InvalidMediaType -> "A media type must be nonblank and at most 256 UTF-8 bytes."
        | ContentError.NegativeByteLength -> "A content byte length must be nonnegative."
        | ContentError.EmptyContent -> "Content needs at least one part."
        | ContentError.InvalidLimit limit -> "The configured " + limit.Message + " limit is invalid."
        | ContentError.LimitExceeded limit -> "Content exceeds the " + limit.Message + " limit."

[<Struct>]
type ContentDigest = private ContentDigest of string

module ContentDigest =
    let compute (bytes: byte[]) =
        bytes |> Sha256.digestBytes |> ContentDigest

    let tryParse (value: string | null) =
        match Option.ofObj value with
        | Some value when Sha256.isDigestText value -> Ok(ContentDigest value)
        | _ -> Error ContentError.InvalidDigest

    let toText (ContentDigest value) = value

[<Struct>]
type ExactText = private ExactText of value: string * utf8ByteLength: int64

module ExactText =
    let tryCreate maximumUtf8Bytes (value: string | null) =
        if maximumUtf8Bytes < 0L then
            Error(ContentError.InvalidLimit ContentLimit.TextUtf8Bytes)
        else
            match value with
            | null -> Error ContentError.MissingText
            | value when int64 value.Length > maximumUtf8Bytes ->
                Error(ContentError.LimitExceeded ContentLimit.TextUtf8Bytes)
            | value ->
                try
                    let actual = int64 (Utf8.byteCount value)

                    if actual > maximumUtf8Bytes then
                        Error(ContentError.LimitExceeded ContentLimit.TextUtf8Bytes)
                    else
                        Ok(ExactText(value, actual))
                with :? EncoderFallbackException ->
                    Error ContentError.InvalidText

    let value (ExactText(value, _)) = value
    let utf8ByteLength (ExactText(_, byteLength)) = byteLength

type ExactContentRef =
    private
        { digestValue: ContentDigest
          mediaTypeText: string
          byteLengthValue: int64
          previewValue: ExactText option }

module ExactContentRef =
    let private maximumMediaTypeUtf8Bytes = 256

    let tryCreate digest (mediaType: string | null) byteLength preview =
        match Option.ofObj mediaType with
        | None -> Error ContentError.InvalidMediaType
        | Some mediaType when
            String.IsNullOrWhiteSpace mediaType
            || mediaType.Length > maximumMediaTypeUtf8Bytes
            ->
            Error ContentError.InvalidMediaType
        | Some _ when byteLength < 0L -> Error ContentError.NegativeByteLength
        | Some mediaType ->
            try
                if Utf8.byteCount mediaType > maximumMediaTypeUtf8Bytes then
                    Error ContentError.InvalidMediaType
                else
                    Ok
                        { digestValue = digest
                          mediaTypeText = mediaType
                          byteLengthValue = byteLength
                          previewValue = preview }
            with :? EncoderFallbackException ->
                Error ContentError.InvalidMediaType

    let digest reference = reference.digestValue
    let mediaType reference = reference.mediaTypeText
    let byteLength reference = reference.byteLengthValue
    let preview reference = reference.previewValue

    /// Neutral description shared by context estimation and content presentation.
    let describe reference =
        let digest = ContentDigest.toText reference.digestValue

        let header =
            $"[content sha256:%s{digest}; %d{reference.byteLengthValue} bytes; %s{reference.mediaTypeText}]"

        match reference.previewValue with
        | Some preview when ExactText.utf8ByteLength preview > 0L ->
            header + "\nPreview may be incomplete.\n" + ExactText.value preview
        | _ -> header

[<RequireQualifiedAccess>]
type ImageDetail =
    | High
    | Original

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

[<RequireQualifiedAccess>]
type ContentPart =
    | Text of ExactText
    | Media of ExactContentRef
    | Image of ExactContentRef * ImageDetail
    | Reference of ExactContentRef

type ContentLimits =
    { maxParts: int
      maxInlineUtf8Bytes: int64
      maxReferencedBytes: int64
      maxPreviewUtf8Bytes: int64 }

module ContentPart =
    let private addWithin limitKind maximum current amount =
        if amount > maximum || current > maximum - amount then
            Error(ContentError.LimitExceeded limitKind)
        else
            Ok(current + amount)

    let private measureContent limits (inlineBytes, referencedBytes, previewBytes) content =
        match content with
        | ContentPart.Text text ->
            addWithin ContentLimit.InlineUtf8Bytes limits.maxInlineUtf8Bytes inlineBytes (ExactText.utf8ByteLength text)
            |> Result.map (fun nextInline -> nextInline, referencedBytes, previewBytes)
        | ContentPart.Image(reference, _)
        | ContentPart.Media reference
        | ContentPart.Reference reference ->
            match
                addWithin
                    ContentLimit.ReferencedBytes
                    limits.maxReferencedBytes
                    referencedBytes
                    (ExactContentRef.byteLength reference)
            with
            | Error error -> Error error
            | Ok nextReferenced ->
                let previewLength =
                    ExactContentRef.preview reference
                    |> Option.map ExactText.utf8ByteLength
                    |> Option.defaultValue 0L

                addWithin ContentLimit.PreviewUtf8Bytes limits.maxPreviewUtf8Bytes previewBytes previewLength
                |> Result.map (fun nextPreview -> inlineBytes, nextReferenced, nextPreview)

    let rec private exceedsPartLimit remaining =
        function
        | [] -> false
        | _ when remaining = 0 -> true
        | _ :: tail -> exceedsPartLimit (remaining - 1) tail

    let rec private measureAll limits measured =
        function
        | [] -> Ok measured
        | head :: tail ->
            match measureContent limits measured head with
            | Error error -> Error error
            | Ok next -> measureAll limits next tail

    let validateAll limits content =
        if limits.maxParts < 0 then
            Error(ContentError.InvalidLimit ContentLimit.Parts)
        elif limits.maxInlineUtf8Bytes < 0L then
            Error(ContentError.InvalidLimit ContentLimit.InlineUtf8Bytes)
        elif limits.maxReferencedBytes < 0L then
            Error(ContentError.InvalidLimit ContentLimit.ReferencedBytes)
        elif limits.maxPreviewUtf8Bytes < 0L then
            Error(ContentError.InvalidLimit ContentLimit.PreviewUtf8Bytes)
        elif exceedsPartLimit limits.maxParts content then
            Error(ContentError.LimitExceeded ContentLimit.Parts)
        else
            measureAll limits (0L, 0L, 0L) content |> Result.map ignore

type AgentContent = private AgentContent of ContentPart list

module AgentContent =
    let tryCreate limits content =
        match content with
        | [] -> Error ContentError.EmptyContent
        | _ ->
            ContentPart.validateAll limits content
            |> Result.map (fun () -> AgentContent content)

    let parts (AgentContent value) = value

    let references (AgentContent value) =
        value
        |> List.choose (function
            | ContentPart.Image(reference, _)
            | ContentPart.Media reference
            | ContentPart.Reference reference -> Some reference
            | ContentPart.Text _ -> None)
