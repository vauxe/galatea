namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.App.ResultWorkflow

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

/// Shapes of the workspace replies. Field names are the JSON member names.
/// A `JsonElement` member is written even when it has no value, so it must be present and may be null.
module WorkspaceReplyWire =
    type GitMarks =
        { staged: bool
          unstaged: bool
          untracked: bool
          conflicted: bool }

    type Entry =
        { name: string
          path: string
          directory: bool
          link: bool
          git: JsonElement }

    type Directory =
        { path: string
          items: Entry list
          cursor: JsonElement
          repository: JsonElement
          complete: bool }

    type StatusEntry =
        { path: string
          index: string
          worktree: string
          untracked: bool
          conflicted: bool
          renamed_from: JsonElement }

    type Status =
        { repository: string
          entries: StatusEntry list
          cursor: JsonElement
          total_entries: int64
          source_version: string
          complete: bool }

    type Hit =
        { path: string
          kind: string
          line: JsonElement
          column: JsonElement
          preview: JsonElement
          preview_truncated: bool }

    type Search =
        { hits: Hit list
          continuation: JsonElement
          skipped_excluded: int64
          skipped_links: int64
          skipped_binary: int64
          skipped_oversized: int64
          complete: bool }

    /// File captures omit `source`; text captures omit `path` and the range.
    type Capture =
        { token: string
          digest: string
          media_type: string
          byte_length: int64
          preview: JsonElement
          preview_truncated: bool
          preview_unavailable: bool
          source_version: JsonElement
          source_verified: bool
          path: string option
          range_start: int64 option
          range_end: int64 option
          source: JsonElement }

    type Mkdir = { path: string; created: bool }

/// Decode workspace replies once, before client state accepts their fields.
module WorkspaceResponse =
    open ReplyChecks

    let private page (complete: bool) (cursor: string option) (paths: string list) =
        let cursor = cursor |> Option.filter ((<>) "")

        result {
            do! check (complete = cursor.IsNone) "$.complete must agree with $.cursor."
            do! check (cursor.IsNone || not (List.isEmpty paths)) "$ is an incomplete page that makes no progress."
            do! check ((Set.ofList paths).Count = paths.Length) "$ repeats a page entry."
            return cursor
        }

    let private directoryEntry (path: string) (wire: WorkspaceReplyWire.Entry) : Result<DirectoryEntry, string> =
        result {
            let! git = nullable<WorkspaceReplyWire.GitMarks> path "git" wire.git
            do! check (wire.name <> "") (at path "name" + " must not be empty.")
            let! entryPath = nonBlank path "path" wire.path

            return
                { name = wire.name
                  path = entryPath
                  directory = wire.directory
                  link = wire.link
                  git =
                    git
                    |> Option.map (fun marks ->
                        { staged = marks.staged
                          unstaged = marks.unstaged
                          untracked = marks.untracked
                          conflicted = marks.conflicted }) }
        }

    let private directory (wire: WorkspaceReplyWire.Directory) : Result<DirectoryPage, string> =
        result {
            let! items = traverseAt "$" "items" directoryEntry wire.items
            let! root = nonBlank "$" "path" wire.path
            let! repository = nullable<string> "$" "repository" wire.repository
            let! cursor = nullable<string> "$" "cursor" wire.cursor
            let! cursor = page wire.complete cursor (items |> List.map _.path)

            return
                { path = root
                  items = items
                  cursor = cursor
                  repository = repository }
        }

    let private statusEntry (path: string) (wire: WorkspaceReplyWire.StatusEntry) : Result<GitStatusEntry, string> =
        let code (name: string) (value: string) =
            check (value.Length = 1) (at path name + " must be one character.")
            |> Result.map (fun () -> value)

        result {
            let! entryPath = nonBlank path "path" wire.path
            let! index = code "index" wire.index
            let! worktree = code "worktree" wire.worktree
            let! renamed = nullable<string> path "renamed_from" wire.renamed_from

            return
                { path = entryPath
                  index = index
                  worktree = worktree
                  untracked = wire.untracked
                  conflicted = wire.conflicted
                  renamed_from = renamed }
        }

    let private gitStatus (wire: WorkspaceReplyWire.Status) : Result<GitStatusPage, string> =
        result {
            let! total = nonnegative "$" "total_entries" wire.total_entries
            let! entries = traverseAt "$" "entries" statusEntry wire.entries
            do! check (int64 entries.Length <= total) "$.entries exceeds $.total_entries."
            let! repository = nonBlank "$" "repository" wire.repository
            let! version = nonBlank "$" "source_version" wire.source_version
            let! cursor = nullable<string> "$" "cursor" wire.cursor
            let! cursor = page wire.complete cursor (entries |> List.map _.path)

            return
                { repository = repository
                  entries = entries
                  cursor = cursor
                  total_entries = total
                  source_version = version }
        }

    let private hit (path: string) (wire: WorkspaceReplyWire.Hit) : Result<FileSearchHit, string> =
        let coordinate (name: string) (element: JsonElement) =
            result {
                let! value = nullable<int64> path name element

                do! check (value |> Option.forall (fun number -> number > 0L)) (at path name + " must start at one.")

                return value
            }

        result {
            let! kind =
                SearchHitKind.tryOfKey wire.kind
                |> ofOption (at path "kind" + " is not a known kind.")

            let! hitPath = nonBlank path "path" wire.path
            let! line = coordinate "line" wire.line
            let! column = coordinate "column" wire.column
            let! preview = nullable<string> path "preview" wire.preview

            return
                { path = hitPath
                  kind = kind
                  line = line
                  column = column
                  preview = preview
                  preview_truncated = wire.preview_truncated }
        }

    let private search (wire: WorkspaceReplyWire.Search) : Result<FileSearchPage, string> =
        result {
            let! hits = traverseAt "$" "hits" hit wire.hits
            let! continuation = nullable<string> "$" "continuation" wire.continuation
            let! excluded = nonnegative "$" "skipped_excluded" wire.skipped_excluded
            let! links = nonnegative "$" "skipped_links" wire.skipped_links
            let! binary = nonnegative "$" "skipped_binary" wire.skipped_binary
            let! oversized = nonnegative "$" "skipped_oversized" wire.skipped_oversized

            let page =
                { hits = hits
                  continuation = continuation
                  skipped_excluded = excluded
                  skipped_links = links
                  skipped_binary = binary
                  skipped_oversized = oversized }

            do! check (wire.complete = page.complete) "$.complete must agree with the skipped content."
            return page
        }

    let private isDigest (digest: string) =
        digest.Length = 64
        && digest
           |> Seq.forall (fun ch -> (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))

    let private fileOrigin (wire: WorkspaceReplyWire.Capture) (version: string option) =
        result {
            do! check (wire.source.ValueKind = JsonValueKind.Undefined) "$.source is not a known field"
            let! path = wire.path |> ofOption "$.path is required"
            let! start = wire.range_start |> ofOption "$.range_start is required"
            let! ending = wire.range_end |> ofOption "$.range_end is required"
            let! start = nonnegative "$" "range_start" start
            let! ending = nonnegative "$" "range_end" ending

            do! check (ending >= start && ending - start = wire.byte_length) "$.range_end disagrees with $.byte_length."

            do! check (version = Some wire.digest) "$.source_version disagrees with $.digest."
            let! path = nonBlank "$" "path" path
            return CaptureOrigin.File(path, start, ending)
        }

    let private textOrigin (wire: WorkspaceReplyWire.Capture) (version: string option) =
        result {
            do! check wire.path.IsNone "$.path is not a known field"
            do! check wire.range_start.IsNone "$.range_start is not a known field"
            do! check wire.range_end.IsNone "$.range_end is not a known field"
            let! element = present "$" "source" wire.source

            let! source =
                CaptureSource.decode element
                |> Result.mapError (Galatea.Runtime.StrictJson.under "$.source")

            do! check (version = source.version) "$.source_version differs from $.source.version."
            return CaptureOrigin.Text source
        }

    let private capture (wire: WorkspaceReplyWire.Capture) : Result<CapturedContent, string> =
        result {
            let! digest = nonBlank "$" "digest" wire.digest
            do! check (isDigest digest) "$.digest must be a 64-character lowercase hexadecimal digest."
            let! length = nonnegative "$" "byte_length" wire.byte_length
            let! preview = nullable<string> "$" "preview" wire.preview

            do!
                check
                    (wire.preview_unavailable = preview.IsNone
                     && not (wire.preview_unavailable && wire.preview_truncated))
                    "$.preview_unavailable disagrees with $.preview."

            let! version = nullable<string> "$" "source_version" wire.source_version

            let! origin =
                if wire.source_verified then
                    fileOrigin wire version
                else
                    textOrigin wire version

            let! token = nonBlank "$" "token" wire.token
            let! mediaType = nonBlank "$" "media_type" wire.media_type

            return
                { token = token
                  digest = digest
                  media_type = mediaType
                  byte_length = length
                  preview = preview
                  preview_truncated = wire.preview_truncated
                  origin = origin }
        }

    /// Decodes a workspace reply for its operation. Error paths start at `$`.
    let decode operation (root: JsonElement) : Result<WorkspaceReply, string> =
        match operation with
        | WorkspaceOperation.List ->
            wire<WorkspaceReplyWire.Directory> "$" root
            |> Result.bind directory
            |> Result.map WorkspaceReply.List
        | WorkspaceOperation.GitStatus ->
            wire<WorkspaceReplyWire.Status> "$" root
            |> Result.bind gitStatus
            |> Result.map WorkspaceReply.GitStatus
        | WorkspaceOperation.Search ->
            wire<WorkspaceReplyWire.Search> "$" root
            |> Result.bind search
            |> Result.map WorkspaceReply.Search
        | WorkspaceOperation.Capture ->
            wire<WorkspaceReplyWire.Capture> "$" root
            |> Result.bind capture
            |> Result.map WorkspaceReply.Capture
        | WorkspaceOperation.Mkdir ->
            wire<WorkspaceReplyWire.Mkdir> "$" root
            |> Result.bind (fun reply ->
                nonBlank "$" "path" reply.path
                |> Result.map (fun path -> WorkspaceReply.Mkdir(path, reply.created)))
        | WorkspaceOperation.Preview -> WorkspaceText.decodePreview root |> Result.map WorkspaceReply.Preview
        | WorkspaceOperation.GitDiff ->
            WorkspaceText.decodeDiff root
            |> Result.map (fun (repository, text) -> WorkspaceReply.GitDiff(repository, text))
