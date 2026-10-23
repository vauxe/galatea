namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json

/// Validated retained-text response. Request ownership remains a client concern.
type RecordTextSlice =
    { entry: string
      field: string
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

module private SliceJson =
    let utf8 = UTF8Encoding(false, true)

    let text name (root: JsonElement) =
        let value = root.GetProperty(name: string)

        if value.ValueKind <> JsonValueKind.String then
            invalidOp (name + " must be text.")

        value.GetString() |> Option.ofObj |> Option.get

    let range totalField (root: JsonElement) =
        let number name =
            let value = root.GetProperty(name: string)
            let mutable number = 0L

            if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt64(&number)) then
                invalidOp (name + " must be a 64-bit integer.")

            number

        let start = number "range_start"
        let finish = number "range_end"
        let total = number totalField
        let complete = root.GetProperty("complete").GetBoolean()

        if
            start < 0L
            || finish < start
            || finish > total
            || finish - start > 16_384L
            || complete <> (finish = total)
            || (not complete && finish = start)
        then
            invalidOp "Invalid retained-content range."

        start, finish, total, complete

    let decode parse (root: JsonElement) =
        try
            if root.ValueKind <> JsonValueKind.Object then
                invalidOp "A retained-content response must be an object."

            let names = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

            if (Set.ofList names).Count <> names.Length then
                invalidOp "Duplicate retained-content property."

            Ok(parse root)
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException
        | :? FormatException
        | :? EncoderFallbackException -> Error "Malformed retained-content response."

module RecordTextSlice =
    let tryDecode root =
        SliceJson.decode
            (fun root ->
                let start, finish, total, complete = SliceJson.range "total_bytes" root
                let text = SliceJson.text "text" root

                if int64 (SliceJson.utf8.GetByteCount text) <> finish - start then
                    invalidOp "Text does not match its byte range."

                { entry = SliceJson.text "entry" root
                  field = SliceJson.text "field" root
                  range_start = start
                  range_end = finish
                  total_bytes = total
                  complete = complete
                  text = text })
            root

module ContentSlice =
    let tryDecode root =
        SliceJson.decode
            (fun root ->
                let start, finish, total, complete = SliceJson.range "byte_length" root
                let mediaType = SliceJson.text "media_type" root

                if String.IsNullOrWhiteSpace mediaType then
                    invalidOp "Content media type must not be empty."

                let base64 = SliceJson.text "base64" root
                let bytes = Convert.FromBase64String base64

                let text =
                    match root.TryGetProperty "text" with
                    | false, _ -> None
                    | true, value when value.ValueKind = JsonValueKind.Null -> None
                    | _ -> Some(SliceJson.text "text" root)

                if
                    int64 bytes.Length <> finish - start
                    || (text |> Option.exists (fun value -> SliceJson.utf8.GetBytes value <> bytes))
                then
                    invalidOp "Content does not match its byte range."

                { digest = SliceJson.text "digest" root
                  media_type = mediaType
                  range_start = start
                  range_end = finish
                  byte_length = total
                  complete = complete
                  text = text
                  base64 = base64 })
            root
