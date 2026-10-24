namespace Galatea.Protocol

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes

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
    { kind: string
      id: string
      version: string option
      path: string option
      baseVersion: string option
      target: string option
      rangeStart: int64 option
      rangeEnd: int64 option }

module CaptureSource =
    let toJson source =
        let root = JsonObject()
        root["kind"] <- JsonValue.Create source.kind
        root["id"] <- JsonValue.Create source.id

        for name, value in
            [ "version", source.version
              "path", source.path
              "base", source.baseVersion
              "target", source.target ] do
            value |> Option.iter (fun value -> root[name] <- JsonValue.Create value)

        for name, value in [ "range_start", source.rangeStart; "range_end", source.rangeEnd ] do
            value |> Option.iter (fun value -> root[name] <- JsonValue.Create value)

        JsonSerializer.SerializeToElement root

    let validate source =
        let required name value =
            if String.IsNullOrWhiteSpace value || Encoding.UTF8.GetByteCount value > 256 then
                invalidOp ("Invalid capture source " + name + ".")

        required "kind" source.kind
        required "id" source.id
        source.version |> Option.iter (required "version")

        if not (List.contains source.kind [ "diff"; "message"; "log"; "text" ]) then
            invalidOp "Unknown capture source kind."

        if source.kind = "diff" then
            required "base" (source.baseVersion |> Option.defaultValue "")
            required "target" (source.target |> Option.defaultValue "")

        for value in [ source.path; source.baseVersion; source.target ] do
            if value |> Option.exists (fun text -> Encoding.UTF8.GetByteCount text > 4096) then
                invalidOp "Capture source fields must be bounded text."

        if
            [ source.rangeStart; source.rangeEnd ]
            |> List.exists (Option.exists (fun value -> value < 0L))
        then
            invalidOp "Capture range must be nonnegative."

        if Encoding.UTF8.GetByteCount((toJson source).GetRawText()) > 4096 then
            invalidOp "Capture source must be a bounded object."

    let ofJson (root: JsonElement) =
        if
            root.ValueKind <> JsonValueKind.Object
            || Encoding.UTF8.GetByteCount(root.GetRawText()) > 4096
        then
            invalidOp "Capture source must be a bounded object."

        WireJson.fields
            "capture source"
            (set
                [ "kind"
                  "id"
                  "version"
                  "path"
                  "base"
                  "target"
                  "range_start"
                  "range_end" ])
            root

        let text name =
            match root.TryGetProperty(name: string) with
            | false, _ -> None
            | true, value when value.ValueKind = JsonValueKind.String -> Some(value.GetString() |> nonNull)
            | _ -> invalidOp (name + " must be text.")

        let source =
            { kind = text "kind" |> Option.defaultValue ""
              id = text "id" |> Option.defaultValue ""
              version = text "version"
              path = text "path"
              baseVersion = text "base"
              target = text "target"
              rangeStart = WireJson.optionalInt64 root "range_start"
              rangeEnd = WireJson.optionalInt64 root "range_end" }

        validate source
        source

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

    let ofJson operation (root: JsonElement) =
        let fields names =
            WireJson.fields
                "workspace request"
                (set ([ "kind"; "id"; "operation"; "session_id"; "workdir" ] @ names))
                root

        let optional name =
            WireJson.optionalText root name |> Option.filter ((<>) "")

        let text name fallback =
            WireJson.optionalText root name |> Option.defaultValue fallback

        let path () = text "path" "."

        let integer name fallback minimum maximum =
            let value = WireJson.optionalInt64 root name |> Option.defaultValue fallback

            if value < minimum || value > maximum then
                invalidOp (name + " is outside its supported range.")

            value

        let size name fallback maximum =
            int (integer name (int64 fallback) 1L (int64 maximum))

        let offset () = integer "offset" 0L 0L Int64.MaxValue

        match operation with
        | WorkspaceOperation.List ->
            fields [ "path"; "cursor"; "page_size"; "show_ignored" ]

            WorkspaceAction.List(
                path (),
                optional "cursor",
                size "page_size" 128 128,
                WireJson.flag root "show_ignored"
            )
        | WorkspaceOperation.Search ->
            fields [ "path"; "query"; "mode"; "continuation"; "page_size" ]

            let mode =
                match text "mode" "paths" with
                | "paths" -> WorkspaceSearchMode.Paths
                | "text" -> WorkspaceSearchMode.Text
                | _ -> invalidOp "Unknown file search mode."

            WorkspaceAction.Search(path (), text "query" "", mode, optional "continuation", size "page_size" 50 128)
        | WorkspaceOperation.Preview ->
            fields [ "path"; "line"; "offset"; "maximum_bytes" ]

            let position =
                match WireJson.optionalInt64 root "line", WireJson.optionalInt64 root "offset" with
                | Some _, Some _ -> invalidOp "Choose either a preview line or byte offset."
                | Some _, None -> PreviewPosition.Line(int (integer "line" 1L 1L (int64 Int32.MaxValue)))
                | None, _ -> PreviewPosition.Offset(offset ())

            WorkspaceAction.Preview(path (), position, size "maximum_bytes" 8192 Int32.MaxValue)
        | WorkspaceOperation.GitStatus ->
            fields [ "path"; "cursor"; "page_size" ]
            WorkspaceAction.GitStatus(path (), optional "cursor", size "page_size" 50 128)
        | WorkspaceOperation.GitDiff ->
            fields [ "path"; "staged"; "offset"; "maximum_bytes"; "expected_version" ]
            let offset = offset ()
            let version = optional "expected_version"

            if offset > 0L && version.IsNone then
                invalidOp "Diff continuation requires expected_version."

            WorkspaceAction.GitDiff(
                path (),
                WireJson.flag root "staged",
                offset,
                size "maximum_bytes" 65536 262144,
                version
            )
        | WorkspaceOperation.Mkdir ->
            fields [ "path" ]
            WorkspaceAction.Mkdir(path ())
        | WorkspaceOperation.Capture ->
            match WireJson.optionalText root "path", WireJson.optionalText root "text" with
            | Some _, Some _ -> invalidOp "Capture must select a file range or supplied text."
            | None, None -> invalidOp "Capture requires path or text."
            | Some path, None ->
                fields [ "path"; "offset"; "maximum_bytes"; "expected_version" ]

                let maximum =
                    WireJson.optionalInt64 root "maximum_bytes"
                    |> Option.map (fun _ -> size "maximum_bytes" 1 Int32.MaxValue)

                WorkspaceAction.CaptureFile(path, offset (), maximum, optional "expected_version")
            | None, Some text ->
                fields [ "text"; "source" ]
                WorkspaceAction.CaptureText(text, CaptureSource.ofJson (root.GetProperty "source"))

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
            root["source"] <- JsonNode.Parse((CaptureSource.toJson source).GetRawText())

        JsonSerializer.SerializeToElement root

type WorkspaceRequest =
    { target: WorkspaceTarget
      action: WorkspaceAction }

module WorkspaceRequest =
    let ofJson operation (root: JsonElement) =
        let target =
            match WireJson.optionalText root "session_id", WireJson.optionalText root "workdir" with
            | Some session, None when not (String.IsNullOrWhiteSpace session) -> WorkspaceTarget.Session session
            | None, Some directory when Path.IsPathFullyQualified directory -> WorkspaceTarget.Directory directory
            | _ -> invalidOp "Workspace requires exactly one Session identity or absolute workdir."

        { target = target
          action = WorkspaceAction.ofJson operation root }

    let toJson id request =
        let root =
            JsonNode.Parse((WorkspaceAction.toJson request.action).GetRawText()) |> nonNull

        root["kind"] <- JsonValue.Create "workspace"
        root["id"] <- JsonValue.Create(id: string)

        root["operation"] <- JsonValue.Create(WorkspaceAction.operation request.action |> WorkspaceOperation.name)

        match request.target with
        | WorkspaceTarget.Session session -> root["session_id"] <- JsonValue.Create session
        | WorkspaceTarget.Directory directory -> root["workdir"] <- JsonValue.Create directory

        JsonSerializer.SerializeToElement root
