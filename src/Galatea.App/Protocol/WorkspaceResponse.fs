namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Nodes

type FileGitStatus =
    { staged: bool
      unstaged: bool
      untracked: bool
      conflicted: bool }

type DirectoryEntry =
    { name: string
      path: string
      directory: bool
      link: bool
      git: FileGitStatus option }

type DirectoryPage =
    { path: string
      items: DirectoryEntry list
      cursor: string option
      repository: string option }

    member this.complete = this.cursor.IsNone

type GitStatusEntry =
    { path: string
      index: string
      worktree: string
      untracked: bool
      conflicted: bool
      renamed_from: string option }

type GitStatusPage =
    { repository: string
      entries: GitStatusEntry list
      cursor: string option
      total_entries: int64
      source_version: string }

    member this.complete = this.cursor.IsNone

type FileSearchHit =
    { path: string
      kind: SearchHitKind
      line: int64 option
      column: int64 option
      preview: string option
      preview_truncated: bool }

type FileSearchPage =
    { hits: FileSearchHit list
      continuation: string option
      skipped_excluded: int64
      skipped_links: int64
      skipped_binary: int64
      skipped_oversized: int64 }

    member this.complete =
        this.skipped_excluded = 0L
        && this.skipped_links = 0L
        && this.skipped_binary = 0L
        && this.skipped_oversized = 0L

[<RequireQualifiedAccess>]
type CaptureOrigin =
    | File of path: string * rangeStart: int64 * rangeEnd: int64
    | Text of CaptureSource

type CapturedContent =
    { token: string
      digest: string
      media_type: string
      byte_length: int64
      preview: string option
      preview_truncated: bool
      origin: CaptureOrigin }

    member this.label =
        match this.origin with
        | CaptureOrigin.File(path, _, _) -> path
        | CaptureOrigin.Text source -> source.id

    member this.sourceVersion =
        match this.origin with
        | CaptureOrigin.File _ -> Some this.digest
        | CaptureOrigin.Text source -> source.version

[<RequireQualifiedAccess>]
type WorkspaceReply =
    | List of DirectoryPage
    | Search of FileSearchPage
    | Preview of WorkspaceText
    | GitStatus of GitStatusPage
    | GitDiff of repository: string * page: WorkspaceText
    | Mkdir of path: string * created: bool
    | Capture of CapturedContent

module WorkspaceReply =
    let operation =
        function
        | WorkspaceReply.List _ -> WorkspaceOperation.List
        | WorkspaceReply.Search _ -> WorkspaceOperation.Search
        | WorkspaceReply.Preview _ -> WorkspaceOperation.Preview
        | WorkspaceReply.GitStatus _ -> WorkspaceOperation.GitStatus
        | WorkspaceReply.GitDiff _ -> WorkspaceOperation.GitDiff
        | WorkspaceReply.Mkdir _ -> WorkspaceOperation.Mkdir
        | WorkspaceReply.Capture _ -> WorkspaceOperation.Capture

    let text =
        function
        | WorkspaceReply.Preview page
        | WorkspaceReply.GitDiff(_, page) -> Some page
        | _ -> None

    let toJson reply : JsonNode =
        match reply with
        | WorkspaceReply.List page -> JsonSerializer.SerializeToNode page |> nonNull
        | WorkspaceReply.Search page -> JsonSerializer.SerializeToNode page |> nonNull
        | WorkspaceReply.GitStatus page -> JsonSerializer.SerializeToNode page |> nonNull
        | WorkspaceReply.Mkdir(path, created) ->
            JsonSerializer.SerializeToNode {| path = path; created = created |} |> nonNull
        | WorkspaceReply.Preview page ->
            JsonSerializer.SerializeToNode
                {| path = page.path
                   source_version = page.version
                   file_byte_length = page.totalBytes
                   range_start = page.rangeStart
                   range_end = page.rangeEnd
                   line_start = page.lineStart
                   complete = page.complete
                   text = page.text
                   media_type = page.mediaType |}
            |> nonNull
        | WorkspaceReply.GitDiff(repository, page) ->
            JsonSerializer.SerializeToNode
                {| repository = repository
                   path = page.path
                   comparison = page.comparison
                   diff = page.text
                   range_start = page.rangeStart
                   range_end = page.rangeEnd
                   total_bytes = page.totalBytes
                   source_version = page.version
                   complete = page.complete |}
            |> nonNull
        | WorkspaceReply.Capture capture ->
            let root = JsonObject()
            root["token"] <- JsonValue.Create capture.token
            root["digest"] <- JsonValue.Create capture.digest
            root["media_type"] <- JsonValue.Create capture.media_type
            root["byte_length"] <- JsonValue.Create capture.byte_length
            root["preview"] <- JsonSerializer.SerializeToNode capture.preview
            root["preview_truncated"] <- JsonValue.Create capture.preview_truncated
            root["preview_unavailable"] <- JsonValue.Create capture.preview.IsNone
            root["source_version"] <- JsonSerializer.SerializeToNode capture.sourceVersion

            match capture.origin with
            | CaptureOrigin.File(path, first, ending) ->
                root["source_verified"] <- JsonValue.Create true
                root["path"] <- JsonValue.Create path
                root["range_start"] <- JsonValue.Create first
                root["range_end"] <- JsonValue.Create ending
            | CaptureOrigin.Text source ->
                root["source_verified"] <- JsonValue.Create false
                root["source"] <- CaptureSource.toJson source

            root

/// Decode workspace replies once, before client state accepts their fields.
module WorkspaceResponse =
    let decode operation (root: JsonElement) =
        try
            let require condition message =
                if not condition then
                    invalidOp message

            let objectValue (value: JsonElement) =
                require (value.ValueKind = JsonValueKind.Object) "Expected an object."
                let names = value.EnumerateObject() |> Seq.map _.Name |> Seq.toList
                require ((Set.ofList names).Count = names.Length) "Duplicate property."

            let field name (value: JsonElement) = value.GetProperty(name: string)

            let text name value =
                let item = field name value
                require (item.ValueKind = JsonValueKind.String) (name + " must be text.")
                item.GetString() |> nonNull

            let required name value =
                let value = text name value
                require (not (String.IsNullOrWhiteSpace value)) (name + " must not be empty.")
                value

            let optionalText name value =
                if (field name value).ValueKind = JsonValueKind.Null then
                    None
                else
                    Some(text name value)

            let flag name value = (field name value).GetBoolean()

            let number name value =
                let item = field name value
                let mutable result = 0L

                require
                    (item.ValueKind = JsonValueKind.Number
                     && item.TryGetInt64(&result)
                     && result >= 0L)
                    (name + " must be a nonnegative integer.")

                result

            let array name value =
                let item = field name value
                require (item.ValueKind = JsonValueKind.Array) (name + " must be an array.")
                item.EnumerateArray() |> Seq.toList

            let page paths =
                let cursor = optionalText "cursor" root |> Option.filter ((<>) "")
                require (flag "complete" root = cursor.IsNone) "Page completion disagrees with its cursor."
                require (cursor.IsNone || not (List.isEmpty paths)) "Incomplete page makes no progress."
                require ((Set.ofList paths).Count = paths.Length) "Duplicate page entry."
                cursor

            objectValue root

            let reply =
                match operation with
                | WorkspaceOperation.List ->
                    let items =
                        array "items" root
                        |> List.map (fun item ->
                            objectValue item
                            let git = field "git" item

                            let marks =
                                if git.ValueKind = JsonValueKind.Null then
                                    None
                                else
                                    objectValue git

                                    Some
                                        { staged = flag "staged" git
                                          unstaged = flag "unstaged" git
                                          untracked = flag "untracked" git
                                          conflicted = flag "conflicted" git }

                            let name = text "name" item
                            require (name <> "") "Directory entry name must not be empty."

                            { name = name
                              path = required "path" item
                              directory = flag "directory" item
                              link = flag "link" item
                              git = marks })

                    WorkspaceReply.List
                        { path = required "path" root
                          items = items
                          repository = optionalText "repository" root
                          cursor = page (items |> List.map _.path) }
                | WorkspaceOperation.GitStatus ->
                    let total = number "total_entries" root

                    let entries =
                        array "entries" root
                        |> List.map (fun entry ->
                            objectValue entry

                            let code name =
                                let value = text name entry
                                require (value.Length = 1) "Invalid Git status code."
                                value

                            { path = required "path" entry
                              index = code "index"
                              worktree = code "worktree"
                              untracked = flag "untracked" entry
                              conflicted = flag "conflicted" entry
                              renamed_from = optionalText "renamed_from" entry })

                    require (int64 entries.Length <= total) "Git page exceeds its total."

                    WorkspaceReply.GitStatus
                        { repository = required "repository" root
                          source_version = required "source_version" root
                          total_entries = total
                          entries = entries
                          cursor = page (entries |> List.map _.path) }
                | WorkspaceOperation.Search ->
                    let hits =
                        array "hits" root
                        |> List.map (fun hit ->
                            objectValue hit
                            let kind = SearchHitKind.ofKey (text "kind" hit)

                            let coordinate name =
                                if (field name hit).ValueKind = JsonValueKind.Null then
                                    None
                                else
                                    let value = number name hit
                                    require (value > 0L) "Search coordinates start at one."
                                    Some value

                            { path = required "path" hit
                              kind = kind
                              line = coordinate "line"
                              column = coordinate "column"
                              preview = optionalText "preview" hit
                              preview_truncated = flag "preview_truncated" hit })

                    let result =
                        { hits = hits
                          continuation = optionalText "continuation" root
                          skipped_excluded = number "skipped_excluded" root
                          skipped_links = number "skipped_links" root
                          skipped_binary = number "skipped_binary" root
                          skipped_oversized = number "skipped_oversized" root }

                    require (flag "complete" root = result.complete) "Search completion disagrees with skipped content."
                    WorkspaceReply.Search result
                | WorkspaceOperation.Capture ->
                    let digest = required "digest" root

                    require
                        (digest.Length = 64
                         && digest
                            |> Seq.forall (fun ch -> (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
                        "Invalid content digest."

                    let length = number "byte_length" root
                    let preview = optionalText "preview" root
                    let unavailable = flag "preview_unavailable" root
                    let truncated = flag "preview_truncated" root

                    require
                        (unavailable = preview.IsNone && not (unavailable && truncated))
                        "Inconsistent capture preview."

                    let version = optionalText "source_version" root

                    let origin =
                        if flag "source_verified" root then
                            let start = number "range_start" root
                            let ending = number "range_end" root

                            require
                                (ending >= start && ending - start = length)
                                "Capture range disagrees with its size."

                            require (version = Some digest) "Capture version disagrees with its digest."
                            CaptureOrigin.File(required "path" root, start, ending)
                        else
                            let source =
                                CaptureSource.decode (field "source" root) |> Result.defaultWith invalidOp

                            require (version = source.version) "Capture version differs from its source."
                            CaptureOrigin.Text source

                    WorkspaceReply.Capture
                        { token = required "token" root
                          digest = digest
                          media_type = required "media_type" root
                          byte_length = length
                          preview = preview
                          preview_truncated = truncated
                          origin = origin }
                | WorkspaceOperation.Mkdir -> WorkspaceReply.Mkdir(required "path" root, flag "created" root)
                | WorkspaceOperation.Preview ->
                    WorkspaceText.tryDecode operation root
                    |> Result.defaultWith invalidOp
                    |> WorkspaceReply.Preview
                | WorkspaceOperation.GitDiff ->
                    let text = WorkspaceText.tryDecode operation root |> Result.defaultWith invalidOp
                    WorkspaceReply.GitDiff(required "repository" root, text)

            Ok reply
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException
        | :? FormatException -> Error "Malformed workspace response."
