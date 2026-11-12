namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json
open Galatea.App.ResultWorkflow

/// A validated file preview or Git diff. Offsets count UTF-8 bytes, not characters.
type WorkspaceText =
    { path: string
      version: string
      text: string option
      rangeStart: int64
      rangeEnd: int64
      totalBytes: int64
      comparison: DiffComparison option
      mediaType: string option
      lineStart: int64 option }

    member this.complete = this.rangeEnd = this.totalBytes

/// Shapes of the file preview and Git diff replies. Field names are the JSON member names.
/// A preview may omit `line_start` when it has no line, so that member also accepts absence.
module WorkspaceTextWire =
    type Preview =
        { path: string
          source_version: string
          file_byte_length: int64
          range_start: int64
          range_end: int64
          line_start: JsonElement
          complete: bool
          text: JsonElement
          media_type: string }

    type Diff =
        { repository: string
          path: string
          comparison: string
          diff: string
          range_start: int64
          range_end: int64
          total_bytes: int64
          source_version: string
          complete: bool }

module WorkspaceText =
    open ReplyChecks

    let private checkRange start ending total complete diff =
        check
            (start >= 0L
             && ending >= start
             && ending <= total
             && complete = (ending = total)
             && not (ending = start && ending < total)
             && not (diff && (ending - start > 262_144L || total > 1_048_576L)))
            "$ has an invalid workspace text range."

    let private checkBytes (text: string option) start ending =
        check
            (text
             |> Option.forall (fun value -> int64 (Encoding.UTF8.GetByteCount value) = ending - start))
            "$.text does not match its byte range."

    let private previewValue (wire: WorkspaceTextWire.Preview) =
        result {
            do! checkRange wire.range_start wire.range_end wire.file_byte_length wire.complete false
            let! text = nullable<string> "$" "text" wire.text
            do! checkBytes text wire.range_start wire.range_end
            let! line = tolerant<int64> "$" "line_start" wire.line_start
            do! check (line |> Option.forall (fun value -> value >= 1L)) "$.line_start must be positive."
            let! path = nonBlank "$" "path" wire.path
            let! version = nonBlank "$" "source_version" wire.source_version
            let! mediaType = nonBlank "$" "media_type" wire.media_type

            return
                { path = path
                  version = version
                  text = text
                  rangeStart = wire.range_start
                  rangeEnd = wire.range_end
                  totalBytes = wire.file_byte_length
                  comparison = None
                  mediaType = Some mediaType
                  lineStart = line }
        }

    let private diffValue (wire: WorkspaceTextWire.Diff) =
        result {
            do! checkRange wire.range_start wire.range_end wire.total_bytes wire.complete true
            do! checkBytes (Some wire.diff) wire.range_start wire.range_end
            let! path = nonBlank "$" "path" wire.path
            let! version = nonBlank "$" "source_version" wire.source_version
            let! repository = nonBlank "$" "repository" wire.repository
            let! comparison = nonBlank "$" "comparison" wire.comparison

            let! comparison =
                DiffComparison.tryOfKey comparison
                |> ofOption "$.comparison is not a known comparison."

            return
                repository,
                { path = path
                  version = version
                  text = Some wire.diff
                  rangeStart = wire.range_start
                  rangeEnd = wire.range_end
                  totalBytes = wire.total_bytes
                  comparison = Some comparison
                  mediaType = None
                  lineStart = None }
        }

    /// Decodes a file preview reply. Error paths start at `$`.
    let decodePreview (root: JsonElement) =
        wire<WorkspaceTextWire.Preview> "$" root |> Result.bind previewValue

    /// Decodes a Git diff reply into its repository and text. Error paths start at `$`.
    let decodeDiff (root: JsonElement) =
        wire<WorkspaceTextWire.Diff> "$" root |> Result.bind diffValue
