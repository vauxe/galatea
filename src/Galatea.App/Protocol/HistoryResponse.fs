namespace Galatea.Protocol

open System
open System.Text.Json

/// A detached conversation page retains the storage snapshot used for pagination.
type HistoryPage =
    { snapshot: int64 option
      entries: HistoryItem list
      cursor: string option }

type InputDraft =
    { input: string
      text: string
      references: CapturedContent list }

[<RequireQualifiedAccess>]
type HistoryReply =
    | InputDraft of InputDraft
    | Conversation of HistoryPage
    | RecordText of RecordTextSlice
    | ContentBytes of ContentSlice

module HistoryReply =
    let view =
        function
        | HistoryReply.InputDraft _ -> "input_draft"
        | HistoryReply.Conversation _ -> "conversation"
        | HistoryReply.RecordText _ -> "record_text"
        | HistoryReply.ContentBytes _ -> "content_bytes"

    let matches request reply =
        match request, reply with
        | HistoryReadView.InputDraft _, HistoryReply.InputDraft _
        | HistoryReadView.Conversation _, HistoryReply.Conversation _
        | HistoryReadView.RecordText _, HistoryReply.RecordText _
        | HistoryReadView.ContentBytes _, HistoryReply.ContentBytes _ -> true
        | _ -> false

    let encode =
        function
        | HistoryReply.InputDraft value ->
            let root = System.Text.Json.Nodes.JsonObject()
            root["input"] <- System.Text.Json.Nodes.JsonValue.Create value.input
            root["text"] <- System.Text.Json.Nodes.JsonValue.Create value.text
            let references = System.Text.Json.Nodes.JsonArray()

            for reference in value.references do
                references.Add(WorkspaceReply.toJson (WorkspaceReply.Capture reference))

            root["references"] <- references
            root :> System.Text.Json.Nodes.JsonNode
        | HistoryReply.Conversation value -> JsonSerializer.SerializeToNode value |> nonNull
        | HistoryReply.RecordText value -> JsonSerializer.SerializeToNode value |> nonNull
        | HistoryReply.ContentBytes value -> JsonSerializer.SerializeToNode value |> nonNull

    let decode view (root: JsonElement) =
        try
            match view with
            | "input_draft" ->
                let references =
                    root.GetProperty("references").EnumerateArray()
                    |> Seq.map (fun value ->
                        match WorkspaceResponse.decode WorkspaceOperation.Capture value with
                        | Ok(WorkspaceReply.Capture reference) -> reference
                        | Ok _ -> invalidOp "Expected a captured reference."
                        | Error error -> invalidOp error)
                    |> Seq.toList

                if references.Length > 128 then
                    invalidOp "Too many restored references."

                let input = root.GetProperty("input").GetString() |> nonNull |> RecordId.create

                Ok(
                    HistoryReply.InputDraft
                        { input = input.value
                          text = root.GetProperty("text").GetString() |> nonNull
                          references = references }
                )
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
