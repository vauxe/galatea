namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text

/// Bounds for host file reads and searches.
type HostFileLimits =
    { maximumPathUtf8Bytes: int64
      maximumOpenBytes: int
      maximumSearchEntries: int
      maximumSearchUtf8Bytes: int64
      maximumSearchHits: int
      maximumSearchPageSize: int
      maximumPreviewUtf8Bytes: int64 }

module HostFileLimits =
    let defaults =
        { maximumPathUtf8Bytes = 4096L
          maximumOpenBytes = 262_144
          maximumSearchEntries = 10_000
          maximumSearchUtf8Bytes = 16_777_216L
          maximumSearchHits = 2048
          maximumSearchPageSize = 128
          maximumPreviewUtf8Bytes = 512L }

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
            HostFilePath.fullPath value
            |> Result.toOption
            |> Option.map Path.TrimEndingDirectorySeparator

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


[<RequireQualifiedAccess>]
type internal WorkspaceAccess =
    | Root of HostFileAuthority
    | WorkingDirectory

type internal HostFileAccess =
    { workspace: WorkspaceAccess
      excluded: string list
      notes: HostFileAuthority }

module internal HostFileAccess =
    /// The configured root, or the working directory without one.
    let authorityFor (access: HostFileAccess) workingDirectory =
        match access.workspace with
        | WorkspaceAccess.Root root -> Ok root
        | WorkspaceAccess.WorkingDirectory ->
            HostFileAuthority.tryCreate workingDirectory access.excluded
            |> Result.mapError _.Message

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

/// Locates a requested path inside a file authority.
module internal HostFileLocation =
    let error path reason = Error { path = path; reason = reason }

    let normalized baseDirectory requested =
        if
            String.IsNullOrWhiteSpace requested
            || int64 (Utf8.byteCount requested) > HostFileLimits.defaults.maximumPathUtf8Bytes
        then
            None
        else
            HostFilePath.fullPathFrom baseDirectory requested |> Result.toOption

    let excluded authority path =
        authority
        |> HostFileAuthority.excluded
        |> List.exists (fun root -> HostFilePath.within root path)

    /// Lexical authority checks. A caller that opens the result by name must also refuse links;
    /// a descriptor-bound open refuses them itself.
    let locate authority workingDirectory requested =
        let root = HostFileAuthority.root authority

        match normalized root workingDirectory with
        | None -> error None HostFileFailure.InvalidPath
        | Some working when not (HostFilePath.within root working) ->
            error (Some working) HostFileFailure.OutsideAuthority
        | Some working when excluded authority working -> error (Some working) HostFileFailure.Excluded
        | Some working when not (Directory.Exists working) -> error (Some working) HostFileFailure.Missing
        | Some working ->
            match normalized working requested with
            | None -> error None HostFileFailure.InvalidPath
            | Some path when not (HostFilePath.within root path) -> error (Some path) HostFileFailure.OutsideAuthority
            | Some path when excluded authority path -> error (Some path) HostFileFailure.Excluded
            | Some path -> Ok(working, path)

    let resolve authority workingDirectory requested =
        match locate authority workingDirectory requested with
        | Error failure -> Error failure
        | Ok(working, _) when HostFileAuthority.containsLink working ->
            error (Some working) HostFileFailure.LinkNotAllowed
        | Ok(_, path) when HostFileAuthority.containsLink path -> error (Some path) HostFileFailure.LinkNotAllowed
        | Ok(_, path) -> Ok path
