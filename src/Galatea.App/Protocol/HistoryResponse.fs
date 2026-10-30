namespace Galatea.Protocol

open System
open System.Text.Json

/// A detached conversation page retains the storage snapshot used for pagination.
type HistoryPage =
    { snapshot: int64 option
      entries: HistoryItem list
      cursor: string option }

[<RequireQualifiedAccess>]
type HistoryReply =
    | Conversation of HistoryPage
    | RecordText of RecordTextSlice
    | ContentBytes of ContentSlice

module HistoryReply =
    let view =
        function
        | HistoryReply.Conversation _ -> "conversation"
        | HistoryReply.RecordText _ -> "record_text"
        | HistoryReply.ContentBytes _ -> "content_bytes"

    let matches request reply =
        match request, reply with
        | HistoryReadView.Conversation _, HistoryReply.Conversation _
        | HistoryReadView.RecordText _, HistoryReply.RecordText _
        | HistoryReadView.ContentBytes _, HistoryReply.ContentBytes _ -> true
        | _ -> false

    let encode =
        function
        | HistoryReply.Conversation value -> JsonSerializer.SerializeToNode value |> nonNull
        | HistoryReply.RecordText value -> JsonSerializer.SerializeToNode value |> nonNull
        | HistoryReply.ContentBytes value -> JsonSerializer.SerializeToNode value |> nonNull

    let decode view (root: JsonElement) =
        try
            match view with
            | "record_text" -> RecordTextSlice.tryDecode root |> Result.map HistoryReply.RecordText
            | "content_bytes" -> ContentSlice.tryDecode root |> Result.map HistoryReply.ContentBytes
            | "conversation" ->
                let snapshot =
                    match root.TryGetProperty "snapshot" with
                    | true, value when value.ValueKind <> JsonValueKind.Null ->
                        let value = value.GetInt64()

                        if value < 0L then
                            invalidOp "History snapshot must be nonnegative."

                        Some value
                    | _ -> None

                let entries = root.GetProperty "entries"

                if entries.ValueKind <> JsonValueKind.Array then
                    invalidOp "History entries must be an array."

                Ok(
                    HistoryReply.Conversation
                        { snapshot = snapshot
                          entries = entries.EnumerateArray() |> Seq.map HistoryItem.ofJson |> Seq.toList
                          cursor = WireJson.optionalText root "cursor" }
                )
            | _ -> Error "Unknown history response view."
        with
        | :? JsonException as error -> Error error.Message
        | :? InvalidOperationException as error -> Error error.Message
        | :? Collections.Generic.KeyNotFoundException -> Error "A history response property is missing."
        | :? FormatException -> Error "Invalid history response number."
