namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Core

[<RequireQualifiedAccess>]
type LocalFileLimit =
    | PathBytes
    | OpenBytes
    | SearchEntries
    | SearchBytes
    | SearchHits
    | SearchPageSize
    | PreviewBytes
    | PatchFiles
    | PatchHunks
    | PatchBytes

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type LocalFileLimitsError =
    | Invalid of LocalFileLimit

    member this.Message =
        match this with
        | LocalFileLimitsError.Invalid limit -> sprintf "The local file limit %A is invalid." limit

type LocalFileLimits =
    private
        { maximumPathUtf8BytesValue: int64
          maximumOpenBytesValue: int
          maximumSearchEntriesValue: int
          maximumSearchUtf8BytesValue: int64
          maximumSearchHitsValue: int
          maximumSearchPageSizeValue: int
          maximumPreviewUtf8BytesValue: int64
          maximumPatchFilesValue: int
          maximumPatchHunksValue: int
          maximumPatchUtf8BytesValue: int64 }

module LocalFileLimits =

    let tryCreate
        maximumPathUtf8Bytes
        maximumOpenBytes
        maximumSearchEntries
        maximumSearchUtf8Bytes
        maximumSearchHits
        maximumSearchPageSize
        maximumPreviewUtf8Bytes
        maximumPatchFiles
        maximumPatchHunks
        maximumPatchUtf8Bytes
        =
        if maximumPathUtf8Bytes < 1L then
            Error(LocalFileLimitsError.Invalid LocalFileLimit.PathBytes)
        elif maximumOpenBytes < 1L || maximumOpenBytes > int64 Array.MaxLength then
            Error(LocalFileLimitsError.Invalid LocalFileLimit.OpenBytes)
        elif maximumSearchEntries < 1 then
            Error(LocalFileLimitsError.Invalid LocalFileLimit.SearchEntries)
        elif maximumSearchUtf8Bytes < 1L then
            Error(LocalFileLimitsError.Invalid LocalFileLimit.SearchBytes)
        elif maximumSearchHits < 1 then
            Error(LocalFileLimitsError.Invalid LocalFileLimit.SearchHits)
        elif maximumSearchPageSize < 1 || maximumSearchPageSize > maximumSearchHits then
            Error(LocalFileLimitsError.Invalid LocalFileLimit.SearchPageSize)
        elif maximumPreviewUtf8Bytes < 1L then
            Error(LocalFileLimitsError.Invalid LocalFileLimit.PreviewBytes)
        elif maximumPatchFiles < 1 then
            Error(LocalFileLimitsError.Invalid LocalFileLimit.PatchFiles)
        elif maximumPatchHunks < 1 then
            Error(LocalFileLimitsError.Invalid LocalFileLimit.PatchHunks)
        elif maximumPatchUtf8Bytes < 1L || maximumPatchUtf8Bytes > int64 Array.MaxLength then
            Error(LocalFileLimitsError.Invalid LocalFileLimit.PatchBytes)
        else
            Ok
                { maximumPathUtf8BytesValue = maximumPathUtf8Bytes
                  maximumOpenBytesValue = int maximumOpenBytes
                  maximumSearchEntriesValue = maximumSearchEntries
                  maximumSearchUtf8BytesValue = maximumSearchUtf8Bytes
                  maximumSearchHitsValue = maximumSearchHits
                  maximumSearchPageSizeValue = maximumSearchPageSize
                  maximumPreviewUtf8BytesValue = maximumPreviewUtf8Bytes
                  maximumPatchFilesValue = maximumPatchFiles
                  maximumPatchHunksValue = maximumPatchHunks
                  maximumPatchUtf8BytesValue = maximumPatchUtf8Bytes }

    let maximumPathUtf8Bytes limits = limits.maximumPathUtf8BytesValue
    let maximumOpenBytes limits = limits.maximumOpenBytesValue
    let maximumSearchEntries limits = limits.maximumSearchEntriesValue
    let maximumSearchUtf8Bytes limits = limits.maximumSearchUtf8BytesValue
    let maximumSearchHits limits = limits.maximumSearchHitsValue
    let maximumSearchPageSize limits = limits.maximumSearchPageSizeValue
    let maximumPreviewUtf8Bytes limits = limits.maximumPreviewUtf8BytesValue
    let maximumPatchFiles limits = limits.maximumPatchFilesValue
    let maximumPatchHunks limits = limits.maximumPatchHunksValue
    let maximumPatchUtf8Bytes limits = limits.maximumPatchUtf8BytesValue

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type LocalAuthorityFailure =
    | InvalidRoot
    | RootIsLink
    | InvalidExclusion

    member this.Message =
        match this with
        | LocalAuthorityFailure.InvalidRoot -> "The file authority root must be an existing absolute directory."
        | LocalAuthorityFailure.RootIsLink -> "The file authority root must not contain a link."
        | LocalAuthorityFailure.InvalidExclusion -> "File authority exclusions must be absolute paths."

type LocalAuthority =
    private
        { rootValue: string
          excludedValues: string list }

module LocalAuthority =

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
        | None -> Error LocalAuthorityFailure.InvalidRoot
        | Some normalized when not (Directory.Exists normalized) -> Error LocalAuthorityFailure.InvalidRoot
        | Some normalized when containsLink normalized -> Error LocalAuthorityFailure.RootIsLink
        | Some normalized ->
            let exclusions = excluded |> List.map fullPath

            if exclusions |> List.exists Option.isNone then
                Error LocalAuthorityFailure.InvalidExclusion
            else
                Ok
                    { rootValue = normalized
                      excludedValues = exclusions |> List.choose id |> List.distinct }

    let root authority = authority.rootValue
    let excluded authority = authority.excludedValues

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type LocalFileFailure =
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
        | LocalFileFailure.InvalidPath -> "The path is invalid."
        | LocalFileFailure.OutsideAuthority -> "The path is outside file authority."
        | LocalFileFailure.Excluded -> "The path is excluded from file authority."
        | LocalFileFailure.LinkNotAllowed -> "The path contains a link."
        | LocalFileFailure.Missing -> "The path does not exist."
        | LocalFileFailure.NotRegularFile -> "The path is not a regular file."
        | LocalFileFailure.InvalidUtf8 -> "The file is not valid UTF-8."
        | LocalFileFailure.LimitExceeded -> "The request exceeds a file limit."
        | LocalFileFailure.InvalidRequest -> "The file request is invalid."
        | LocalFileFailure.SnapshotChanged -> "The files changed during the operation."
        | LocalFileFailure.IoFailure message -> "File I/O failed: " + message

[<StructuredFormatDisplay("{Message}")>]
type LocalFileError =
    { path: string option
      reason: LocalFileFailure }

    member this.Message =
        match this.path with
        | Some path -> path + ": " + this.reason.Message
        | None -> this.reason.Message

type LocalOpenRequest =
    { path: string
      offset: int64
      maximumBytes: int option }

type LocalOpen =
    private
        { pathValue: string
          digestValue: ContentDigest
          mediaTypeValue: string
          fileByteLengthValue: int64
          rangeStartValue: int64
          bytesValue: byte[]
          textValue: string option }

module LocalOpen =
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
type LocalSearchMode =
    | Paths
    | Text

type LocalSearchRequest =
    { path: string
      mode: LocalSearchMode
      query: string
      continuation: string option
      pageSize: int }

[<RequireQualifiedAccess>]
type LocalSearchHitKind =
    | File
    | Directory
    | Text

type LocalSearchHit =
    private
        { pathValue: string
          kindValue: LocalSearchHitKind
          lineValue: int option
          byteColumnValue: int64 option
          previewValue: string option
          previewTruncatedValue: bool }

module LocalSearchHit =
    let path value = value.pathValue
    let kind value = value.kindValue
    let line value = value.lineValue
    let byteColumn value = value.byteColumnValue
    let preview value = value.previewValue
    let previewTruncated value = value.previewTruncatedValue

type LocalSearchPage =
    private
        { hitValues: LocalSearchHit list
          continuationValue: string option
          completeValue: bool
          skippedExcludedValue: int
          skippedLinksValue: int
          skippedBinaryValue: int
          skippedOversizedValue: int }

module LocalSearchPage =
    let hits value = value.hitValues
    let continuation value = value.continuationValue
    let complete value = value.completeValue
    let skippedExcluded value = value.skippedExcludedValue
    let skippedLinks value = value.skippedLinksValue
    let skippedBinary value = value.skippedBinaryValue
    let skippedOversized value = value.skippedOversizedValue

type LocalPatchHunk =
    { offset: int64
      oldText: string
      newText: string }

[<RequireQualifiedAccess>]
type LocalPatchChange =
    | Create of path: string * content: string
    | Update of path: string * expectedDigest: ContentDigest * hunks: LocalPatchHunk list
    | Delete of path: string * expectedDigest: ContentDigest

type LocalPatchRequest = { changes: LocalPatchChange list }

type LocalPatchHooks = { beforeCommit: int -> unit }

type LocalPatchReport =
    private
        { confirmedPathValues: string list
          unresolvedPathValues: string list
          intendedDigestValues: (string * ContentDigest option) list
          failureValue: string option }

module LocalPatchReport =
    let confirmedPaths value = value.confirmedPathValues
    let unresolvedPaths value = value.unresolvedPathValues
    let intendedDigests value = value.intendedDigestValues
    let failure value = value.failureValue

[<RequireQualifiedAccess>]
type LocalPatchOutcome =
    | Applied of LocalPatchReport
    | Refused of LocalFileError
    | Indeterminate of LocalPatchReport

[<RequireQualifiedAccess>]
type LocalPatchObservedState =
    | Original
    | Intended
    | Changed

type LocalPatchInspection =
    private
        { itemValues: (string * LocalPatchObservedState) list
          stateValue: string }

module LocalPatchInspection =
    let items value = value.itemValues
    let state value = value.stateValue
