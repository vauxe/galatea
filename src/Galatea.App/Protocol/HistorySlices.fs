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

/// Shape of the retained-text response. Field names are the JSON member names.
module SliceWire =
    type RecordText =
        { entry: string
          field: string
          range_start: int64
          range_end: int64
          total_bytes: int64
          complete: bool
          text: string }

module private SliceChecks =
    let range start finish total complete =
        check
            (start >= 0L
             && finish >= start
             && finish <= total
             && finish - start <= 16_384L
             && complete = (finish = total)
             && (complete || finish > start))
            "$ has an invalid retained-content range."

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

            let! field = RecordField.tryOfKey wire.field |> Result.mapError ((+) "$.field ")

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
    let private validate (slice: ContentSlice) =
        result {
            do! SliceChecks.range slice.range_start slice.range_end slice.byte_length slice.complete
            do! check (not (String.IsNullOrWhiteSpace slice.media_type)) "$.media_type must not be empty."
            let! bytes = SliceChecks.bytes slice.base64

            do!
                check
                    (int64 bytes.Length = slice.range_end - slice.range_start
                     && slice.text |> Option.forall (fun value -> Encoding.UTF8.GetBytes value = bytes))
                    "$.base64 does not match its byte range."

            return slice
        }

    /// Decodes a content response. Error paths start at `$`.
    let tryDecode (root: JsonElement) =
        ReplyChecks.wire<ContentSlice> "$" root |> Result.bind validate
