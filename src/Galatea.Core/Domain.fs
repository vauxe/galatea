namespace Galatea.Core

open System
open System.Text

[<RequireQualifiedAccess>]
type SourceField =
    | Adapter
    | Channel
    | Principal
    | Assurance

[<RequireQualifiedAccess>]
type SourceError =
    | Missing of SourceField
    | TooLarge of field: SourceField * maximumUtf8Bytes: int * observedAtLeastUtf8Bytes: int
    | InvalidUtf8 of SourceField

module private SourceValue =
    let maximumUtf8Bytes = 256

    let tryCreate field (value: string) =
        if String.IsNullOrEmpty value then
            Error(SourceError.Missing field)
        elif value.Length > maximumUtf8Bytes then
            Error(SourceError.TooLarge(field, maximumUtf8Bytes, value.Length))
        else
            try
                let actual = Utf8.byteCount value

                if actual > maximumUtf8Bytes then
                    Error(SourceError.TooLarge(field, maximumUtf8Bytes, actual))
                else
                    Ok value
            with :? EncoderFallbackException ->
                Error(SourceError.InvalidUtf8 field)

type AuthenticatedPrincipal =
    private
        { identityText: string
          assuranceText: string }

module AuthenticatedPrincipal =
    let tryCreate identity assurance =
        match
            SourceValue.tryCreate SourceField.Principal identity, SourceValue.tryCreate SourceField.Assurance assurance
        with
        | Ok validIdentity, Ok validAssurance ->
            Ok
                { identityText = validIdentity
                  assuranceText = validAssurance }
        | Error error, _
        | _, Error error -> Error error

    let identity principal = principal.identityText
    let assurance principal = principal.assuranceText

type EventSource =
    private
        { adapterText: string
          channelText: string
          principal: AuthenticatedPrincipal option }

module EventSource =
    let tryCreate adapter channel principal =
        match SourceValue.tryCreate SourceField.Adapter adapter, SourceValue.tryCreate SourceField.Channel channel with
        | Ok validAdapter, Ok validChannel ->
            Ok
                { adapterText = validAdapter
                  channelText = validChannel
                  principal = principal }
        | Error error, _
        | _, Error error -> Error error

    let adapter source = source.adapterText
    let channel source = source.channelText
    let authenticatedPrincipal source = source.principal

[<RequireQualifiedAccess>]
type ContentValueLimit =
    | Bytes
    | TextUtf8Bytes

[<RequireQualifiedAccess>]
type ContentError =
    | MissingBytes
    | InvalidDigest
    | MissingText
    | InvalidText
    | InvalidMediaType
    | NegativeByteLength
    | InvalidLimit of ContentValueLimit
    | LimitExceeded of ContentValueLimit

[<Struct>]
type ContentDigest = private ContentDigest of string

module ContentDigest =
    let private toDigest (bytes: byte[]) =
        bytes |> ContentAddress.digestBytes |> ContentDigest

    let compute maximumBytes (bytes: byte array | null) =
        if maximumBytes < 0L then
            Error(ContentError.InvalidLimit ContentValueLimit.Bytes)
        else
            match bytes with
            | null -> Error ContentError.MissingBytes
            | bytes when bytes.LongLength > maximumBytes -> Error(ContentError.LimitExceeded ContentValueLimit.Bytes)
            | bytes -> Ok(toDigest bytes)

    let tryParse (value: string | null) =
        match Option.ofObj value with
        | Some value when ContentAddress.isDigestText value -> Ok(ContentDigest value)
        | _ -> Error ContentError.InvalidDigest

    let toText (ContentDigest value) = value

[<Struct>]
type ExactText = private ExactText of value: string * utf8ByteLength: int64

module ExactText =
    let tryCreate maximumUtf8Bytes (value: string | null) =
        if maximumUtf8Bytes < 0L then
            Error(ContentError.InvalidLimit ContentValueLimit.TextUtf8Bytes)
        else
            match value with
            | null -> Error ContentError.MissingText
            | value when int64 value.Length > maximumUtf8Bytes ->
                Error(ContentError.LimitExceeded ContentValueLimit.TextUtf8Bytes)
            | value ->
                try
                    let actual = int64 (Utf8.byteCount value)

                    if actual > maximumUtf8Bytes then
                        Error(ContentError.LimitExceeded ContentValueLimit.TextUtf8Bytes)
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

[<RequireQualifiedAccess>]
type ContentPart =
    | Text of ExactText
    | Media of ExactContentRef
    | Reference of ExactContentRef

[<RequireQualifiedAccess>]
type EventKind =
    | Input
    | Startup
    | Reminder
    | CapabilityResult
    | Continuation

type ContentLimits =
    { maxParts: int
      maxInlineUtf8Bytes: int64
      maxReferencedBytes: int64
      maxPreviewUtf8Bytes: int64 }

[<RequireQualifiedAccess>]
type ContentLimit =
    | Parts
    | InlineUtf8Bytes
    | ReferencedBytes
    | PreviewUtf8Bytes

[<RequireQualifiedAccess>]
type ContentValidationError =
    | InvalidLimit of ContentLimit
    | LimitExceeded of ContentLimit

module ContentPart =
    let private addWithin limitKind maximum current amount =
        if amount > maximum || current > maximum - amount then
            Error(ContentValidationError.LimitExceeded limitKind)
        else
            Ok(current + amount)

    let private measureContent limits (inlineBytes, referencedBytes, previewBytes) content =
        match content with
        | ContentPart.Text text ->
            addWithin ContentLimit.InlineUtf8Bytes limits.maxInlineUtf8Bytes inlineBytes (ExactText.utf8ByteLength text)
            |> Result.map (fun nextInline -> nextInline, referencedBytes, previewBytes)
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

    let validate limits content =
        if limits.maxParts < 0 then
            Error(ContentValidationError.InvalidLimit ContentLimit.Parts)
        elif limits.maxInlineUtf8Bytes < 0L then
            Error(ContentValidationError.InvalidLimit ContentLimit.InlineUtf8Bytes)
        elif limits.maxReferencedBytes < 0L then
            Error(ContentValidationError.InvalidLimit ContentLimit.ReferencedBytes)
        elif limits.maxPreviewUtf8Bytes < 0L then
            Error(ContentValidationError.InvalidLimit ContentLimit.PreviewUtf8Bytes)
        elif exceedsPartLimit limits.maxParts content then
            Error(ContentValidationError.LimitExceeded ContentLimit.Parts)
        else
            measureAll limits (0L, 0L, 0L) content |> Result.map ignore

type AgentEvent =
    private
        { idValue: EventId
          threadValue: ThreadId
          sourceValue: EventSource
          kindValue: EventKind
          contentValue: ContentPart list }

module AgentEvent =
    let tryAdmit limits eventId threadId source kind content =
        match ContentPart.validate limits content with
        | Error error -> Error error
        | Ok() ->
            Ok
                { idValue = eventId
                  threadValue = threadId
                  sourceValue = source
                  kindValue = kind
                  contentValue = content }

    let id event = event.idValue
    let thread event = event.threadValue
    let source event = event.sourceValue
    let kind event = event.kindValue
    let content event = event.contentValue
