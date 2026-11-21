namespace Galatea.Protocol

open System.Text.Json
open System.Text.Json.Nodes
open Galatea.App.ResultWorkflow
open Galatea.Json

/// A page of the active conversation: its messages oldest first and the tasks they refer to. The page retains
/// the storage position it was read at; the cursor continues toward older messages.
type ConversationPage =
    { snapshot: int64 option
      messages: MessageSnapshot list
      tasks: TaskSnapshot list
      cursor: string option }

type InputDraft = { input: string; text: string }

[<RequireQualifiedAccess>]
type HistoryReply =
    | InputDraft of InputDraft
    | Conversation of ConversationPage
    | RecordText of RecordTextSlice
    | ContentBytes of ContentSlice

/// Shape of the `input_draft` reply. Field names are the JSON member names.
module HistoryReplyWire =
    type InputDraft = { input: RecordId; text: string }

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
            let root = JsonObject()
            JsonOut.text root "input" value.input
            JsonOut.text root "text" value.text
            root :> JsonNode
        | HistoryReply.Conversation value -> HostJson.serializeToNode value |> nonNull
        | HistoryReply.RecordText value -> HostJson.serializeToNode value |> nonNull
        | HistoryReply.ContentBytes value -> HostJson.serializeToNode value |> nonNull

    let views = [ "input_draft"; "conversation"; "record_text"; "content_bytes" ]

    let private inputDraft (wire: HistoryReplyWire.InputDraft) =
        Ok(
            HistoryReply.InputDraft
                { input = wire.input.value
                  text = wire.text }
        )

    let private conversation (page: ConversationPage) =
        result {
            do!
                check
                    (page.snapshot |> Option.forall (fun value -> value >= 0L))
                    "$.snapshot must be a nonnegative integer."

            let! _ = traverseAt "$" "messages" ConversationRecords.validateMessage page.messages
            let! _ = traverseAt "$" "tasks" ConversationRecords.validateTask page.tasks
            return HistoryReply.Conversation page
        }

    /// Decodes the `items` of a history reply for its `view`. Error paths start at `$`.
    let decode (view: string) (root: JsonElement) : Result<HistoryReply, string> =
        match view with
        | "input_draft" -> wire<HistoryReplyWire.InputDraft> "$" root |> Result.bind inputDraft
        | "conversation" -> wire<ConversationPage> "$" root |> Result.bind conversation
        | "record_text" -> RecordTextSlice.tryDecode root |> Result.map HistoryReply.RecordText
        | "content_bytes" -> ContentSlice.tryDecode root |> Result.map HistoryReply.ContentBytes
        | _ -> Error "$ is not a reply for a known history view."
