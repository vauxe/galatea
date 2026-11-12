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
    let parse =
        function
        | "list" -> WorkspaceOperation.List
        | "search" -> WorkspaceOperation.Search
        | "preview" -> WorkspaceOperation.Preview
        | "git_status" -> WorkspaceOperation.GitStatus
        | "git_diff" -> WorkspaceOperation.GitDiff
        | "mkdir" -> WorkspaceOperation.Mkdir
        | "capture" -> WorkspaceOperation.Capture
        | _ -> invalidOp "Unknown workspace operation."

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
        root["kind"] <- JsonValue.Create source.kind.key
        root["id"] <- JsonValue.Create source.id

        for name, value in
            [ "version", source.version
              "path", source.path
              "base", source.baseVersion
              "target", source.target ] do
            value |> Option.iter (fun value -> root[name] <- JsonValue.Create value)

        for name, value in [ "range_start", source.rangeStart; "range_end", source.rangeEnd ] do
            value |> Option.iter (fun value -> root[name] <- JsonValue.Create value)

        root

    let validate source =
        let invalidIdentity =
            [ "id", source.id
              match source.version with
              | Some version -> "version", version
              | None -> ()
              if source.kind = CaptureKind.Diff then
                  "base", source.baseVersion |> Option.defaultValue ""
                  "target", source.target |> Option.defaultValue "" ]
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
                    |> Option.exists (fun length -> length <= 4096))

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

            do!
                validate source
                |> Result.mapError (fun reason -> "$ is not a valid capture source. " + reason)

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
/// Every shape names its target members, `session_id` and `workdir`.
module WorkspaceWire =
    type List =
        { kind: string
          id: string
          operation: string
          session_id: JsonElement
          workdir: JsonElement
          path: JsonElement
          cursor: JsonElement
          page_size: int64 option
          show_ignored: bool option }

    type Search =
        { kind: string
          id: string
          operation: string
          session_id: JsonElement
          workdir: JsonElement
          path: JsonElement
          query: JsonElement
          mode: JsonElement
          continuation: JsonElement
          page_size: int64 option }

    type Preview =
        { kind: string
          id: string
          operation: string
          session_id: JsonElement
          workdir: JsonElement
          path: JsonElement
          line: int64 option
          offset: int64 option
          maximum_bytes: int64 option }

    type GitStatus =
        { kind: string
          id: string
          operation: string
          session_id: JsonElement
          workdir: JsonElement
          path: JsonElement
          cursor: JsonElement
          page_size: int64 option }

    type GitDiff =
        { kind: string
          id: string
          operation: string
          session_id: JsonElement
          workdir: JsonElement
          path: JsonElement
          staged: bool option
          offset: int64 option
          maximum_bytes: int64 option
          expected_version: JsonElement }

    type Mkdir =
        { kind: string
          id: string
          operation: string
          session_id: JsonElement
          workdir: JsonElement
          path: JsonElement }

    type CaptureFile =
        { kind: string
          id: string
          operation: string
          session_id: JsonElement
          workdir: JsonElement
          path: string
          offset: int64 option
          maximum_bytes: int64 option
          expected_version: JsonElement }

    type CaptureText =
        { kind: string
          id: string
          operation: string
          session_id: JsonElement
          workdir: JsonElement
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

    /// The target members a request names, with the action they accompany.
    type Parts =
        { session_id: string option
          workdir: string option
          action: WorkspaceAction }

    let private parts (sessionId: JsonElement) (workdir: JsonElement) action =
        result {
            let! session = RequestChecks.optionalText "$.session_id" sessionId
            let! directory = RequestChecks.optionalText "$.workdir" workdir

            let value: Parts =
                { session_id = session
                  workdir = directory
                  action = action }

            return value
        }

    /// Optional text members take null as absent; an empty value is also absent when `blank` is set.
    let private text (path: string) (blank: bool) (value: JsonElement) =
        RequestChecks.optionalText path value
        |> Result.map (if blank then RequestChecks.blankToNone else id)

    let private list root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.List> root
            let! path = text "$.path" false wire.path
            let! cursor = text "$.cursor" true wire.cursor
            let! size = RequestChecks.size "$.page_size" 128 128 wire.page_size

            return!
                WorkspaceAction.List(defaultArg path ".", cursor, size, defaultArg wire.show_ignored false)
                |> parts wire.session_id wire.workdir
        }

    let private search root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.Search> root
            let! path = text "$.path" false wire.path
            let! query = text "$.query" false wire.query
            let! mode = text "$.mode" false wire.mode
            let! continuation = text "$.continuation" true wire.continuation
            let! size = RequestChecks.size "$.page_size" 50 128 wire.page_size

            let! mode =
                match defaultArg mode "paths" with
                | "paths" -> Ok WorkspaceSearchMode.Paths
                | "text" -> Ok WorkspaceSearchMode.Text
                | _ -> Error "$.mode must be paths or text."

            return!
                WorkspaceAction.Search(defaultArg path ".", defaultArg query "", mode, continuation, size)
                |> parts wire.session_id wire.workdir
        }

    let private preview root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.Preview> root
            let! path = text "$.path" false wire.path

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

            return!
                WorkspaceAction.Preview(defaultArg path ".", position, maximum)
                |> parts wire.session_id wire.workdir
        }

    let private gitStatus root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.GitStatus> root
            let! path = text "$.path" false wire.path
            let! cursor = text "$.cursor" true wire.cursor
            let! size = RequestChecks.size "$.page_size" 50 128 wire.page_size

            return!
                WorkspaceAction.GitStatus(defaultArg path ".", cursor, size)
                |> parts wire.session_id wire.workdir
        }

    let private gitDiff root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.GitDiff> root
            let! path = text "$.path" false wire.path
            let! version = text "$.expected_version" true wire.expected_version
            let! offset = RequestChecks.bounded "$.offset" 0L 0L Int64.MaxValue wire.offset
            let! maximum = RequestChecks.size "$.maximum_bytes" 65536 262144 wire.maximum_bytes

            do! check (offset = 0L || version.IsSome) "$.expected_version is required when $.offset is positive."

            return!
                WorkspaceAction.GitDiff(defaultArg path ".", defaultArg wire.staged false, offset, maximum, version)
                |> parts wire.session_id wire.workdir
        }

    let private mkdir root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.Mkdir> root
            let! path = text "$.path" false wire.path
            return! WorkspaceAction.Mkdir(defaultArg path ".") |> parts wire.session_id wire.workdir
        }

    let private captureFile root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.CaptureFile> root
            let! version = text "$.expected_version" true wire.expected_version
            let! offset = RequestChecks.bounded "$.offset" 0L 0L Int64.MaxValue wire.offset

            let! maximum =
                wire.maximum_bytes
                |> traverseOption (fun value -> RequestChecks.size "$.maximum_bytes" 1 Int32.MaxValue (Some value))

            return!
                WorkspaceAction.CaptureFile(wire.path, offset, maximum, version)
                |> parts wire.session_id wire.workdir
        }

    let private captureText root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<WorkspaceWire.CaptureText> root

            let! source =
                match wire.source.ValueKind with
                | JsonValueKind.Undefined -> Error "$.source is required"
                | _ ->
                    CaptureSource.decode wire.source
                    |> Result.mapError (RequestChecks.under "$.source")

            return!
                WorkspaceAction.CaptureText(wire.text, source)
                |> parts wire.session_id wire.workdir
        }

    let private capture (root: JsonElement) =
        let has (name: string) = fst (root.TryGetProperty name)

        match has "path", has "text" with
        | true, true -> Error "$.text cannot be combined with $.path. Capture a file range or supplied text."
        | false, false -> Error "$.path or $.text is required."
        | true, false -> captureFile root
        | false, true -> captureText root

    /// Decodes the whole request object and returns its target members with the action.
    let decodeParts (root: JsonElement) : Result<Parts, string> =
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

    let decode (root: JsonElement) : Result<WorkspaceAction, string> = decodeParts root |> Result.map _.action

    let toJson action =
        let root = JsonObject()
        let text (name: string) (value: string) = root[name] <- JsonValue.Create value
        let number (name: string) (value: int64) = root[name] <- JsonValue.Create value
        let optional name value = value |> Option.iter (text name)
        let path value = text "path" value

        match action with
        | WorkspaceAction.List(value, cursor, size, ignored) ->
            path value
            optional "cursor" cursor
            number "page_size" (int64 size)
            root["show_ignored"] <- JsonValue.Create ignored
        | WorkspaceAction.Search(value, query, mode, continuation, size) ->
            path value
            text "query" query
            optional "continuation" continuation
            number "page_size" (int64 size)

            text
                "mode"
                (match mode with
                 | WorkspaceSearchMode.Paths -> "paths"
                 | WorkspaceSearchMode.Text -> "text")
        | WorkspaceAction.Preview(value, position, maximum) ->
            path value
            number "maximum_bytes" (int64 maximum)

            match position with
            | PreviewPosition.Offset offset -> number "offset" offset
            | PreviewPosition.Line line -> number "line" (int64 line)
        | WorkspaceAction.GitStatus(value, cursor, size) ->
            path value
            optional "cursor" cursor
            number "page_size" (int64 size)
        | WorkspaceAction.GitDiff(value, staged, offset, maximum, version) ->
            path value
            number "offset" offset
            number "maximum_bytes" (int64 maximum)
            optional "expected_version" version
            root["staged"] <- JsonValue.Create staged
        | WorkspaceAction.Mkdir value -> path value
        | WorkspaceAction.CaptureFile(value, offset, maximum, version) ->
            path value
            number "offset" offset
            optional "expected_version" version
            maximum |> Option.iter (int64 >> number "maximum_bytes")
        | WorkspaceAction.CaptureText(value, source) ->
            text "text" value
            root["source"] <- CaptureSource.toJson source

        root

type WorkspaceRequest =
    { target: WorkspaceTarget
      action: WorkspaceAction }

module WorkspaceRequest =
    let private target (parts: WorkspaceAction.Parts) =
        match parts.session_id, parts.workdir with
        | Some session, None when not (String.IsNullOrWhiteSpace session) -> Ok(WorkspaceTarget.Session session)
        | None, Some directory when Path.IsPathFullyQualified directory -> Ok(WorkspaceTarget.Directory directory)
        | _ -> Error "$ requires exactly one Session identity or absolute workdir."

    let decode (root: JsonElement) : Result<WorkspaceRequest, string> =
        result {
            let! parts = WorkspaceAction.decodeParts root
            let! target = target parts

            return
                { target = target
                  action = parts.action }
        }

    let toJson id request =
        let root = WorkspaceAction.toJson request.action

        root["kind"] <- JsonValue.Create "workspace"
        root["id"] <- JsonValue.Create(id: string)

        root["operation"] <- JsonValue.Create(WorkspaceAction.operation request.action |> WorkspaceOperation.name)

        match request.target with
        | WorkspaceTarget.Session session -> root["session_id"] <- JsonValue.Create session
        | WorkspaceTarget.Directory directory -> root["workdir"] <- JsonValue.Create directory

        root
