namespace Galatea.Protocol

open System.Text.Json

/// A retained-text response. Request ownership remains a client concern.
type RecordTextSlice =
    { record: RecordId
      field: RecordField
      range_start: int64
      range_end: int64
      total_bytes: int64
      complete: bool
      text: string }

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
    | InputDraft of draft: InputDraft
    | Conversation of page: ConversationPage
    | RecordText of slice: RecordTextSlice

module HistoryReply =
    let matches request reply =
        match request, reply with
        | HistoryReadView.InputDraft _, HistoryReply.InputDraft _
        | HistoryReadView.Conversation _, HistoryReply.Conversation _
        | HistoryReadView.RecordText _, HistoryReply.RecordText _ -> true
        | _ -> false
