namespace Galatea.Protocol

open System
open System.Text.Json
open Galatea.App.ResultWorkflow
open Galatea.Runtime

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

/// Shapes of the `input_draft` and `conversation` replies. Field names are the JSON member names.
/// The `snapshot` and `cursor` members are written even when they have no value.
module HistoryReplyWire =
    type InputDraft =
        { input: string
          text: string
          references: JsonElement list }

    type Conversation =
        { snapshot: JsonElement
          entries: JsonElement list
          cursor: JsonElement }

module HistoryReply =
    open ReplyChecks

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

    let views = [ "input_draft"; "conversation"; "record_text"; "content_bytes" ]

    let private capture (path: string) (element: JsonElement) =
        match WorkspaceResponse.decode WorkspaceOperation.Capture element with
        | Ok(WorkspaceReply.Capture reference) -> Ok reference
        | Ok _ -> Error(path + " must be a captured reference.")
        | Error error -> Error(StrictJson.under path error)

    let private inputDraft (wire: HistoryReplyWire.InputDraft) =
        result {
            do! check (wire.references.Length <= 128) "$.references has more than 128 items."
            let! references = traverseAt "$" "references" capture wire.references
            let! input = recordId "$" "input" wire.input

            return
                HistoryReply.InputDraft
                    { input = input.value
                      text = wire.text
                      references = references }
        }

    let private conversation (wire: HistoryReplyWire.Conversation) =
        result {
            let! snapshot = nullable<int64> "$" "snapshot" wire.snapshot

            do! check (snapshot |> Option.forall (fun value -> value >= 0L)) "$.snapshot must be a nonnegative integer."

            let! cursor = nullable<string> "$" "cursor" wire.cursor
            let! entries = traverseAt "$" "entries" HistoryItem.decodeAt wire.entries

            return
                HistoryReply.Conversation
                    { snapshot = snapshot
                      entries = entries
                      cursor = cursor }
        }

    /// Decodes the `items` of a history reply for its `view`. Error paths start at `$`.
    let decode (view: string) (root: JsonElement) : Result<HistoryReply, string> =
        match view with
        | "input_draft" -> wire<HistoryReplyWire.InputDraft> "$" root |> Result.bind inputDraft
        | "conversation" -> wire<HistoryReplyWire.Conversation> "$" root |> Result.bind conversation
        | "record_text" -> RecordTextSlice.tryDecode root |> Result.map HistoryReply.RecordText
        | "content_bytes" -> ContentSlice.tryDecode root |> Result.map HistoryReply.ContentBytes
        | _ -> Error "$ is not a reply for a known history view."
