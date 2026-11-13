namespace Galatea.Protocol

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.App.ResultWorkflow

[<RequireQualifiedAccess>]
type WorkspaceOperation =
    | List
    | Search
    | Preview
    | GitStatus
    | GitDiff
    | Mkdir
    | Capture

module WorkspaceOperation =
    /// Maps a wire operation name. The error path names the `operation` member of the reply.
    let parse =
        function
        | "list" -> Ok WorkspaceOperation.List
        | "search" -> Ok WorkspaceOperation.Search
        | "preview" -> Ok WorkspaceOperation.Preview
        | "git_status" -> Ok WorkspaceOperation.GitStatus
        | "git_diff" -> Ok WorkspaceOperation.GitDiff
        | "mkdir" -> Ok WorkspaceOperation.Mkdir
        | "capture" -> Ok WorkspaceOperation.Capture
        | _ -> Error "$.operation is not a known workspace operation."

    let name =
        function
        | WorkspaceOperation.List -> "list"
        | WorkspaceOperation.Search -> "search"
        | WorkspaceOperation.Preview -> "preview"
        | WorkspaceOperation.GitStatus -> "git_status"
        | WorkspaceOperation.GitDiff -> "git_diff"
        | WorkspaceOperation.Mkdir -> "mkdir"
        | WorkspaceOperation.Capture -> "capture"

[<RequireQualifiedAccess>]
type WorkspaceTarget =
    | Session of string
    | Directory of string

[<RequireQualifiedAccess>]
type PreviewPosition =
    | Offset of int64
    | Line of int

[<RequireQualifiedAccess>]
type WorkspaceSearchMode =
    | Paths
    | Text

/// User-supplied provenance stays unverified, even when it names a file.
type CaptureSource =
    { kind: CaptureKind
      id: string
      version: string option
      path: string option
      baseVersion: string option
      target: string option
      rangeStart: int64 option
      rangeEnd: int64 option }

/// Shape of a capture source object. Field names are the JSON member names.
module CaptureSourceWire =
    type Source =
        { kind: string
          id: string
          version: string option
          path: string option
          ``base``: string option
          target: string option
          range_start: int64 option
          range_end: int64 option }

module CaptureSource =
    let toJson source =
        let root = JsonObject()
        JsonOut.text root "kind" source.kind.key
        JsonOut.text root "id" source.id
        JsonOut.optText root "version" source.version
        JsonOut.optText root "path" source.path
        JsonOut.optText root "base" source.baseVersion
        JsonOut.optText root "target" source.target
        JsonOut.optInt64 root "range_start" source.rangeStart
        JsonOut.optInt64 root "range_end" source.rangeEnd
        root

    let validate source =
        let invalidIdentity =
            [ "id", source.id
              yield! source.version |> Option.map (fun v -> "version", v) |> Option.toList
              if source.kind = CaptureKind.Diff then
                  "base", defaultArg source.baseVersion ""
                  "target", defaultArg source.target "" ]
            |> List.tryFind (fun (_, value) ->
                String.IsNullOrWhiteSpace value || Encoding.UTF8.GetByteCount value > 256)

        match invalidIdentity with
        | Some(name, _) -> Error("Invalid capture source " + name + ".")
        | None when
            [ source.path; source.baseVersion; source.target ]
            |> List.exists (Option.exists (fun text -> Encoding.UTF8.GetByteCount text > 4096))
            ->
            Error "Capture source fields must be bounded text."
        | None when
            [ source.rangeStart; source.rangeEnd ]
            |> List.exists (Option.exists (fun value -> value < 0L))
            ->
            Error "Capture range must be nonnegative."
        | None when Encoding.UTF8.GetByteCount((toJson source).ToJsonString()) > 4096 ->
            Error "Capture source must be a bounded object."
        | None -> Ok()

    /// Decodes a source object. Error paths are relative to the object.
    let decode (root: JsonElement) : Result<CaptureSource, string> =
        result {
            let bounded =
                root.ValueKind = JsonValueKind.Object
                && (RequestChecks.utf8Length (root.GetRawText())
                    |> Option.exists (fun n -> n <= 4096))

            do! check bounded "$ must be an object of at most 4096 UTF-8 bytes."
            let! wire = Galatea.Runtime.StrictJson.decodeElement<CaptureSourceWire.Source> root
            let! kind = CaptureKind.tryOfKey wire.kind |> ofOption "$.kind is not a known capture kind."

            let source =
                { kind = kind
                  id = wire.id
                  version = wire.version
                  path = wire.path
                  baseVersion = wire.``base``
                  target = wire.target
                  rangeStart = wire.range_start
                  rangeEnd = wire.range_end }

            do! validate source |> Result.mapError ((+) "$ is not a valid capture source. ")
            return source
        }

[<RequireQualifiedAccess>]
type WorkspaceAction =
    | List of path: string * cursor: string option * pageSize: int * showIgnored: bool
    | Search of path: string * query: string * mode: WorkspaceSearchMode * continuation: string option * pageSize: int
    | Preview of path: string * position: PreviewPosition * maximumBytes: int
    | GitStatus of path: string * cursor: string option * pageSize: int
    | GitDiff of path: string * staged: bool * offset: int64 * maximumBytes: int * expectedVersion: string option
    | Mkdir of path: string
    | CaptureFile of path: string * offset: int64 * maximumBytes: int option * expectedVersion: string option
    | CaptureText of text: string * source: CaptureSource

/// Shapes of the `workspace` requests, one per operation. Field names are the JSON member names.
module WorkspaceWire =
    type List =
        { kind: string
          id: string
          operation: string
          session_id: string option
          workdir: string option
          path: string option
          cursor: string option
          page_size: int64 option
          show_ignored: bool option }

    type Search =
        { kind: string
          id: string
          operation: string
          session_id: string option
          workdir: string option
          path: string option
          query: string option
          mode: string option
          continuation: string option
          page_size: int64 option }

    type Preview =
        { kind: string
          id: string
          operation: string
          session_id: string option
          workdir: string option
          path: string option
          line: int64 option
          offset: int64 option
          maximum_bytes: int64 option }

    type GitStatus =
        { kind: string
          id: string
          operation: string
          session_id: string option
          workdir: string option
          path: string option
          cursor: string option
          page_size: int64 option }

    type GitDiff =
        { kind: string
          id: string
          operation: string
          session_id: string option
          workdir: string option
          path: string option
          staged: bool option
          offset: int64 option
          maximum_bytes: int64 option
          expected_version: string option }

    type Mkdir =
        { kind: string
          id: string
          operation: string
          session_id: string option
          workdir: string option
          path: string option }

    type CaptureFile =
        { kind: string
          id: string
          operation: string
          session_id: string option
          workdir: string option
          path: string
          offset: int64 option
          maximum_bytes: int64 option
          expected_version: string option }

    type CaptureText =
        { kind: string
          id: string
          operation: string
          session_id: string option
          workdir: string option
          text: string
          source: JsonElement }

module WorkspaceAction =
    let operation =
        function
        | WorkspaceAction.List _ -> WorkspaceOperation.List
        | WorkspaceAction.Search _ -> WorkspaceOperation.Search
        | WorkspaceAction.Preview _ -> WorkspaceOperation.Preview
        | WorkspaceAction.GitStatus _ -> WorkspaceOperation.GitStatus
        | WorkspaceAction.GitDiff _ -> WorkspaceOperation.GitDiff
        | WorkspaceAction.Mkdir _ -> WorkspaceOperation.Mkdir
        | WorkspaceAction.CaptureFile _
        | WorkspaceAction.CaptureText _ -> WorkspaceOperation.Capture

    let path =
        function
        | WorkspaceAction.List(path, _, _, _)
        | WorkspaceAction.Search(path, _, _, _, _)
        | WorkspaceAction.Preview(path, _, _)
        | WorkspaceAction.GitStatus(path, _, _)
        | WorkspaceAction.GitDiff(path, _, _, _, _)
        | WorkspaceAction.Mkdir path
        | WorkspaceAction.CaptureFile(path, _, _, _) -> path
        | WorkspaceAction.CaptureText _ -> ""

    let private list root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.List> root
            let! size = RequestChecks.size "$.page_size" 128 128 wire.page_size

            return
                wire.session_id,
                wire.workdir,
                WorkspaceAction.List(
                    defaultArg wire.path ".",
                    RequestChecks.blankToNone wire.cursor,
                    size,
                    defaultArg wire.show_ignored false
                )
        }

    let private search root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.Search> root
            let! size = RequestChecks.size "$.page_size" 50 128 wire.page_size

            let! mode =
                match defaultArg wire.mode "paths" with
                | "paths" -> Ok WorkspaceSearchMode.Paths
                | "text" -> Ok WorkspaceSearchMode.Text
                | _ -> Error "$.mode must be paths or text."

            return
                wire.session_id,
                wire.workdir,
                WorkspaceAction.Search(
                    defaultArg wire.path ".",
                    defaultArg wire.query "",
                    mode,
                    RequestChecks.blankToNone wire.continuation,
                    size
                )
        }

    let private preview root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.Preview> root

            let! position =
                match wire.line, wire.offset with
                | Some _, Some _ -> Error "$.line cannot be combined with $.offset. Choose a line or a byte offset."
                | Some _, None ->
                    RequestChecks.bounded "$.line" 1L 1L (int64 Int32.MaxValue) wire.line
                    |> Result.map (int >> PreviewPosition.Line)
                | None, _ ->
                    RequestChecks.bounded "$.offset" 0L 0L Int64.MaxValue wire.offset
                    |> Result.map PreviewPosition.Offset

            let! maximum = RequestChecks.size "$.maximum_bytes" 8192 Int32.MaxValue wire.maximum_bytes
            return wire.session_id, wire.workdir, WorkspaceAction.Preview(defaultArg wire.path ".", position, maximum)
        }

    let private gitStatus root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.GitStatus> root
            let! size = RequestChecks.size "$.page_size" 50 128 wire.page_size

            return
                wire.session_id,
                wire.workdir,
                WorkspaceAction.GitStatus(defaultArg wire.path ".", RequestChecks.blankToNone wire.cursor, size)
        }

    let private gitDiff root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.GitDiff> root
            let version = RequestChecks.blankToNone wire.expected_version
            let! offset = RequestChecks.bounded "$.offset" 0L 0L Int64.MaxValue wire.offset
            let! maximum = RequestChecks.size "$.maximum_bytes" 65536 262144 wire.maximum_bytes
            do! check (offset = 0L || version.IsSome) "$.expected_version is required when $.offset is positive."

            return
                wire.session_id,
                wire.workdir,
                WorkspaceAction.GitDiff(
                    defaultArg wire.path ".",
                    defaultArg wire.staged false,
                    offset,
                    maximum,
                    version
                )
        }

    let private mkdir root =
        Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.Mkdir> root
        |> Result.map (fun wire -> wire.session_id, wire.workdir, WorkspaceAction.Mkdir(defaultArg wire.path "."))

    let private captureFile root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.CaptureFile> root
            let! offset = RequestChecks.bounded "$.offset" 0L 0L Int64.MaxValue wire.offset

            let! maximum =
                wire.maximum_bytes
                |> traverseOption (fun value -> RequestChecks.size "$.maximum_bytes" 1 Int32.MaxValue (Some value))

            return
                wire.session_id,
                wire.workdir,
                WorkspaceAction.CaptureFile(wire.path, offset, maximum, RequestChecks.blankToNone wire.expected_version)
        }

    let private captureText root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.CaptureText> root

            let! source =
                if wire.source.ValueKind = JsonValueKind.Undefined then
                    Error "$.source is required"
                else
                    CaptureSource.decode wire.source
                    |> Result.mapError (Galatea.Runtime.StrictJson.under "$.source")

            return wire.session_id, wire.workdir, WorkspaceAction.CaptureText(wire.text, source)
        }

    let private capture (root: JsonElement) =
        match fst (root.TryGetProperty "path"), fst (root.TryGetProperty "text") with
        | true, true -> Error "$.text cannot be combined with $.path. Capture a file range or supplied text."
        | false, false -> Error "$.path or $.text is required."
        | true, false -> captureFile root
        | false, true -> captureText root

    let internal decodeParts (root: JsonElement) =
        Galatea.Runtime.StrictJson.decodeTaggedElement
            "operation"
            [ "list", list
              "search", search
              "preview", preview
              "git_status", gitStatus
              "git_diff", gitDiff
              "mkdir", mkdir
              "capture", capture ]
            root

    let decode (root: JsonElement) : Result<WorkspaceAction, string> =
        decodeParts root |> Result.map (fun (_, _, action) -> action)

    let toJson action =
        let root = JsonObject()

        match action with
        | WorkspaceAction.List(value, cursor, size, ignored) ->
            JsonOut.text root "path" value
            JsonOut.optText root "cursor" cursor
            JsonOut.int32 root "page_size" size
            JsonOut.flag root "show_ignored" ignored
        | WorkspaceAction.Search(value, query, mode, continuation, size) ->
            JsonOut.text root "path" value
            JsonOut.text root "query" query
            JsonOut.optText root "continuation" continuation
            JsonOut.int32 root "page_size" size
            JsonOut.text root "mode" (if mode = WorkspaceSearchMode.Paths then "paths" else "text")
        | WorkspaceAction.Preview(value, position, maximum) ->
            JsonOut.text root "path" value
            JsonOut.int32 root "maximum_bytes" maximum

            match position with
            | PreviewPosition.Offset offset -> JsonOut.int64 root "offset" offset
            | PreviewPosition.Line line -> JsonOut.int32 root "line" line
        | WorkspaceAction.GitStatus(value, cursor, size) ->
            JsonOut.text root "path" value
            JsonOut.optText root "cursor" cursor
            JsonOut.int32 root "page_size" size
        | WorkspaceAction.GitDiff(value, staged, offset, maximum, version) ->
            JsonOut.text root "path" value
            JsonOut.int64 root "offset" offset
            JsonOut.int32 root "maximum_bytes" maximum
            JsonOut.optText root "expected_version" version
            JsonOut.flag root "staged" staged
        | WorkspaceAction.Mkdir value -> JsonOut.text root "path" value
        | WorkspaceAction.CaptureFile(value, offset, maximum, version) ->
            JsonOut.text root "path" value
            JsonOut.int64 root "offset" offset
            JsonOut.optText root "expected_version" version
            maximum |> Option.iter (JsonOut.int32 root "maximum_bytes")
        | WorkspaceAction.CaptureText(value, source) ->
            JsonOut.text root "text" value
            root["source"] <- CaptureSource.toJson source

        root

type WorkspaceRequest =
    { target: WorkspaceTarget
      action: WorkspaceAction }

module WorkspaceRequest =
    let decode (root: JsonElement) : Result<WorkspaceRequest, string> =
        result {
            let! sessionId, workdir, action = WorkspaceAction.decodeParts root

            let! target =
                match sessionId, workdir with
                | Some session, None when not (String.IsNullOrWhiteSpace session) -> Ok(WorkspaceTarget.Session session)
                | None, Some directory when Path.IsPathFullyQualified directory ->
                    Ok(WorkspaceTarget.Directory directory)
                | _ -> Error "$ requires exactly one Session identity or absolute workdir."

            return { target = target; action = action }
        }

    let toJson id request =
        let root = WorkspaceAction.toJson request.action
        JsonOut.text root "kind" "workspace"
        JsonOut.text root "id" id
        JsonOut.text root "operation" (WorkspaceAction.operation request.action |> WorkspaceOperation.name)

        match request.target with
        | WorkspaceTarget.Session session -> JsonOut.text root "session_id" session
        | WorkspaceTarget.Directory directory -> JsonOut.text root "workdir" directory

        root
