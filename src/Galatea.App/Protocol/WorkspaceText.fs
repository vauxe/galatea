namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json

/// A validated file preview or Git diff. Offsets count UTF-8 bytes, not characters.
type WorkspaceText =
    { path: string
      version: string
      text: string option
      rangeStart: int64
      rangeEnd: int64
      totalBytes: int64
      comparison: string option
      mediaType: string option
      lineStart: int64 option }

    member this.complete = this.rangeEnd = this.totalBytes

module WorkspaceText =
    let tryDecode operation (root: JsonElement) =
        try
            if root.ValueKind <> JsonValueKind.Object then
                invalidOp "Workspace text must be an object."

            let names = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

            if (Set.ofList names).Count <> names.Length then
                invalidOp "Duplicate workspace text property."

            let text name =
                let value = root.GetProperty(name: string)

                if value.ValueKind <> JsonValueKind.String then
                    invalidOp (name + " must be text.")

                value.GetString() |> Option.ofObj |> Option.get

            let required name =
                let value = text name

                if String.IsNullOrWhiteSpace value then
                    invalidOp (name + " must not be empty.")

                value

            let number name =
                let value = root.GetProperty(name: string)
                let mutable number = 0L

                if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt64(&number)) then
                    invalidOp (name + " must be a 64-bit integer.")

                number

            let diff = operation = WorkspaceOperation.GitDiff

            if not diff && operation <> WorkspaceOperation.Preview then
                invalidOp "Not a workspace text operation."

            let start = number "range_start"
            let ending = number "range_end"
            let total = number (if diff then "total_bytes" else "file_byte_length")

            if
                start < 0L
                || ending < start
                || ending > total
                || root.GetProperty("complete").GetBoolean() <> (ending = total)
                || (ending = start && ending < total)
                || (diff && (ending - start > 262_144L || total > 1_048_576L))
            then
                invalidOp "Invalid workspace text range."

            let content =
                if diff then
                    Some(text "diff")
                elif root.GetProperty("text").ValueKind = JsonValueKind.Null then
                    None
                else
                    Some(text "text")

            if
                content
                |> Option.exists (fun value -> int64 (UTF8Encoding(false, true).GetByteCount value) <> ending - start)
            then
                invalidOp "Workspace text does not match its byte range."

            let line =
                match root.TryGetProperty "line_start" with
                | false, _ -> None
                | true, value when value.ValueKind = JsonValueKind.Null -> None
                | _ ->
                    let line = number "line_start"

                    if line < 1L then
                        invalidOp "Invalid preview line."

                    Some line

            let comparison = if diff then Some(required "comparison") else None

            if
                comparison
                |> Option.exists (fun value ->
                    not (List.contains value [ "HEAD to index"; "index to working tree"; "empty to working tree" ]))
            then
                invalidOp "Unknown diff comparison."

            Ok
                { path = required "path"
                  version = required "source_version"
                  text = content
                  rangeStart = start
                  rangeEnd = ending
                  totalBytes = total
                  comparison = comparison
                  mediaType = if diff then None else Some(required "media_type")
                  lineStart = line }
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException
        | :? FormatException
        | :? EncoderFallbackException -> Error "Malformed workspace text response."
