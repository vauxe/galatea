namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Core

[<RequireQualifiedAccess>]
type HostFileLimit =
    | PathBytes
    | OpenBytes
    | SearchEntries
    | SearchBytes
    | SearchHits
    | SearchPageSize
    | PreviewBytes

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type HostFileLimitsError =
    | Invalid of HostFileLimit

    member this.Message =
        match this with
        | HostFileLimitsError.Invalid limit ->
            let name =
                match limit with
                | HostFileLimit.PathBytes -> "PathBytes"
                | HostFileLimit.OpenBytes -> "OpenBytes"
                | HostFileLimit.SearchEntries -> "SearchEntries"
                | HostFileLimit.SearchBytes -> "SearchBytes"
                | HostFileLimit.SearchHits -> "SearchHits"
                | HostFileLimit.SearchPageSize -> "SearchPageSize"
                | HostFileLimit.PreviewBytes -> "PreviewBytes"

            sprintf "The local file limit %s is invalid." name

type HostFileLimits =
    private
        { maximumPathUtf8BytesValue: int64
          maximumOpenBytesValue: int
          maximumSearchEntriesValue: int
          maximumSearchUtf8BytesValue: int64
          maximumSearchHitsValue: int
          maximumSearchPageSizeValue: int
          maximumPreviewUtf8BytesValue: int64 }

module HostFileLimits =

    let tryCreate
        maximumPathUtf8Bytes
        maximumOpenBytes
        maximumSearchEntries
        maximumSearchUtf8Bytes
        maximumSearchHits
        maximumSearchPageSize
        maximumPreviewUtf8Bytes
        =
        if maximumPathUtf8Bytes < 1L then
            Error(HostFileLimitsError.Invalid HostFileLimit.PathBytes)
        elif maximumOpenBytes < 1L || maximumOpenBytes > int64 Array.MaxLength then
            Error(HostFileLimitsError.Invalid HostFileLimit.OpenBytes)
        elif maximumSearchEntries < 1 then
            Error(HostFileLimitsError.Invalid HostFileLimit.SearchEntries)
        elif maximumSearchUtf8Bytes < 1L then
            Error(HostFileLimitsError.Invalid HostFileLimit.SearchBytes)
        elif maximumSearchHits < 1 then
            Error(HostFileLimitsError.Invalid HostFileLimit.SearchHits)
        elif maximumSearchPageSize < 1 || maximumSearchPageSize > maximumSearchHits then
            Error(HostFileLimitsError.Invalid HostFileLimit.SearchPageSize)
        elif maximumPreviewUtf8Bytes < 1L then
            Error(HostFileLimitsError.Invalid HostFileLimit.PreviewBytes)
        else
            Ok
                { maximumPathUtf8BytesValue = maximumPathUtf8Bytes
                  maximumOpenBytesValue = int maximumOpenBytes
                  maximumSearchEntriesValue = maximumSearchEntries
                  maximumSearchUtf8BytesValue = maximumSearchUtf8Bytes
                  maximumSearchHitsValue = maximumSearchHits
                  maximumSearchPageSizeValue = maximumSearchPageSize
                  maximumPreviewUtf8BytesValue = maximumPreviewUtf8Bytes }

    let maximumPathUtf8Bytes limits = limits.maximumPathUtf8BytesValue
    let maximumOpenBytes limits = limits.maximumOpenBytesValue
    let maximumSearchEntries limits = limits.maximumSearchEntriesValue
    let maximumSearchUtf8Bytes limits = limits.maximumSearchUtf8BytesValue
    let maximumSearchHits limits = limits.maximumSearchHitsValue
    let maximumSearchPageSize limits = limits.maximumSearchPageSizeValue
    let maximumPreviewUtf8Bytes limits = limits.maximumPreviewUtf8BytesValue

    let defaults =
        tryCreate 4096L 262_144L 10_000 16_777_216L 2048 128 512L
        |> Result.mapError _.Message
        |> Result.defaultWith invalidOp

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type HostFileAuthorityFailure =
    | InvalidRoot
    | RootIsLink
    | InvalidExclusion

    member this.Message =
        match this with
        | HostFileAuthorityFailure.InvalidRoot -> "The file authority root must be an existing absolute directory."
        | HostFileAuthorityFailure.RootIsLink -> "The file authority root must not contain a link."
        | HostFileAuthorityFailure.InvalidExclusion -> "File authority exclusions must be absolute paths."

type HostFileAuthority =
    private
        { rootValue: string
          excludedValues: string list }

module HostFileAuthority =

    let private fullPath value =
        if String.IsNullOrWhiteSpace value then
            None
        else
            try
                Some(Path.TrimEndingDirectorySeparator(Path.GetFullPath value))
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> None

    let private isLink (path: string) =
        try
            File.GetAttributes(path).HasFlag FileAttributes.ReparsePoint
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> false

    let rec internal containsLink (path: string) =
        isLink path
        || (match Path.GetDirectoryName path with
            | null
            | "" -> false
            | parent -> containsLink parent)

    let tryCreate root excluded =
        match fullPath root with
        | None -> Error HostFileAuthorityFailure.InvalidRoot
        | Some normalized when not (Directory.Exists normalized) -> Error HostFileAuthorityFailure.InvalidRoot
        | Some normalized when containsLink normalized -> Error HostFileAuthorityFailure.RootIsLink
        | Some normalized ->
            let exclusions = excluded |> List.map fullPath

            if exclusions |> List.exists Option.isNone then
                Error HostFileAuthorityFailure.InvalidExclusion
            else
                Ok
                    { rootValue = normalized
                      excludedValues = exclusions |> List.choose id |> List.distinct }

    let root authority = authority.rootValue
    let excluded authority = authority.excludedValues

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type HostFileFailure =
    | InvalidPath
    | OutsideAuthority
    | Excluded
    | LinkNotAllowed
    | Missing
    | NotRegularFile
    | InvalidUtf8
    | LimitExceeded
    | InvalidRequest
    | SnapshotChanged
    | IoFailure of message: string

    member this.Message =
        match this with
        | HostFileFailure.InvalidPath -> "The path is invalid."
        | HostFileFailure.OutsideAuthority -> "The path is outside file authority."
        | HostFileFailure.Excluded -> "The path is excluded from file authority."
        | HostFileFailure.LinkNotAllowed -> "The path contains a link."
        | HostFileFailure.Missing -> "The path does not exist."
        | HostFileFailure.NotRegularFile -> "The path is not a regular file."
        | HostFileFailure.InvalidUtf8 -> "The file is not valid UTF-8."
        | HostFileFailure.LimitExceeded -> "The request exceeds a file limit."
        | HostFileFailure.InvalidRequest -> "The file request is invalid."
        | HostFileFailure.SnapshotChanged -> "The files changed during the operation."
        | HostFileFailure.IoFailure message -> "File I/O failed: " + message

[<StructuredFormatDisplay("{Message}")>]
type HostFileError =
    { path: string option
      reason: HostFileFailure }

    member this.Message =
        match this.path with
        | Some path -> path + ": " + this.reason.Message
        | None -> this.reason.Message

type HostFileReadRequest =
    { path: string
      offset: int64
      maximumBytes: int option }

type HostFileReadResult =
    private
        { pathValue: string
          digestValue: ContentDigest
          mediaTypeValue: string
          fileByteLengthValue: int64
          rangeStartValue: int64
          bytesValue: byte[]
          textValue: string option }

module HostFileReadResult =
    let path value = value.pathValue
    let digest value = value.digestValue
    let mediaType value = value.mediaTypeValue
    let byteLength value = value.bytesValue.LongLength
    let fileByteLength value = value.fileByteLengthValue
    let rangeStart value = value.rangeStartValue

    let rangeEnd value =
        value.rangeStartValue + value.bytesValue.LongLength

    let complete value =
        rangeEnd value = value.fileByteLengthValue

    let bytes value = Array.copy value.bytesValue
    let text value = value.textValue

[<RequireQualifiedAccess>]
type HostFileSearchMode =
    | Paths
    | Text

type HostFileSearchRequest =
    { path: string
      mode: HostFileSearchMode
      query: string
      continuation: string option
      pageSize: int }

[<RequireQualifiedAccess>]
type HostFileSearchHitKind =
    | File
    | Directory
    | Text

type HostFileSearchHit =
    private
        { pathValue: string
          kindValue: HostFileSearchHitKind
          lineValue: int option
          byteColumnValue: int64 option
          previewValue: string option
          previewTruncatedValue: bool }

module HostFileSearchHit =
    let path value = value.pathValue
    let kind value = value.kindValue
    let line value = value.lineValue
    let byteColumn value = value.byteColumnValue
    let preview value = value.previewValue
    let previewTruncated value = value.previewTruncatedValue

type HostFileSearchPage =
    private
        { hitValues: HostFileSearchHit list
          continuationValue: string option
          completeValue: bool
          skippedExcludedValue: int
          skippedLinksValue: int
          skippedBinaryValue: int
          skippedOversizedValue: int }

module HostFileSearchPage =
    let hits value = value.hitValues
    let continuation value = value.continuationValue
    let complete value = value.completeValue
    let skippedExcluded value = value.skippedExcludedValue
    let skippedLinks value = value.skippedLinksValue
    let skippedBinary value = value.skippedBinaryValue
    let skippedOversized value = value.skippedOversizedValue
