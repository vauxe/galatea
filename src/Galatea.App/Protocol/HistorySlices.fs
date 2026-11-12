namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json
open Galatea.Runtime
open Galatea.App.ResultWorkflow

/// Validated retained-text response. Request ownership remains a client concern.
type RecordTextSlice =
    { entry: string
      field: RecordField
      range_start: int64
      range_end: int64
      total_bytes: int64
      complete: bool
      text: string }

/// Validated content response, retained without reparsing JSON in views.
type ContentSlice =
    { digest: string
      media_type: string
      range_start: int64
      range_end: int64
      byte_length: int64
      complete: bool
      text: string option
      base64: string }

/// Shapes of the retained-content responses. Field names are the JSON member names.
/// Content text accepts absence and null: both mean the bytes have no text form.
module SliceWire =
    type RecordText =
        { entry: string
          field: string
          range_start: int64
          range_end: int64
          total_bytes: int64
          complete: bool
          text: string }

    type Content =
        { digest: string
          media_type: string
          range_start: int64
          range_end: int64
          byte_length: int64
          complete: bool
          text: JsonElement
          base64: string }

module private SliceChecks =
    /// Checks a byte range and returns it with its completeness.
    let range start finish total complete =
        if
            start < 0L
            || finish < start
            || finish > total
            || finish - start > 16_384L
            || complete <> (finish = total)
            || (not complete && finish = start)
        then
            Error "$ has an invalid retained-content range."
        else
            Ok()

    let bytes (base64: string) =
        let buffer = Array.zeroCreate<byte> (base64.Length / 4 * 3 + 3)
        let mutable written = 0

        if Convert.TryFromBase64String(base64, Span<byte> buffer, &written) then
            Ok(Array.sub buffer 0 written)
        else
            Error "$.base64 must be valid base64 text."

module RecordTextSlice =
    let private validate (wire: SliceWire.RecordText) =
        result {
            do! SliceChecks.range wire.range_start wire.range_end wire.total_bytes wire.complete

            do!
                check
                    (int64 (Encoding.UTF8.GetByteCount wire.text) = wire.range_end - wire.range_start)
                    "$.text does not match its byte range."

            let! field =
                RecordField.tryOfKey wire.field
                |> Result.mapError (fun reason -> "$.field " + reason)

            return
                { entry = wire.entry
                  field = field
                  range_start = wire.range_start
                  range_end = wire.range_end
                  total_bytes = wire.total_bytes
                  complete = wire.complete
                  text = wire.text }
        }

    /// Decodes a retained-text response. Error paths start at `$`.
    let tryDecode (root: JsonElement) =
        ReplyChecks.wire<SliceWire.RecordText> "$" root |> Result.bind validate

module ContentSlice =
    let private validate (wire: SliceWire.Content) =
        result {
            do! SliceChecks.range wire.range_start wire.range_end wire.byte_length wire.complete
            do! check (not (String.IsNullOrWhiteSpace wire.media_type)) "$.media_type must not be empty."
            let! bytes = SliceChecks.bytes wire.base64
            let! text = ReplyChecks.tolerant<string> "$" "text" wire.text

            do!
                check
                    (int64 bytes.Length = wire.range_end - wire.range_start
                     && text |> Option.forall (fun value -> Encoding.UTF8.GetBytes value = bytes))
                    "$.base64 does not match its byte range."

            return
                { digest = wire.digest
                  media_type = wire.media_type
                  range_start = wire.range_start
                  range_end = wire.range_end
                  byte_length = wire.byte_length
                  complete = wire.complete
                  text = text
                  base64 = wire.base64 }
        }

    /// Decodes a content response. Error paths start at `$`.
    let tryDecode (root: JsonElement) =
        ReplyChecks.wire<SliceWire.Content> "$" root |> Result.bind validate
