namespace Galatea.Protocol

open System.Text.Json

/// A retained-text response. Request ownership remains a client concern.
type RecordTextSlice =
    {
        record: RecordId
        field: RecordField
        range_start: int64
        range_end: int64
        total_bytes: int64
        complete: bool
        text: string
    }

/// A page of the active conversation: its messages oldest first and the tasks they refer to. The page retains
/// the storage position it was read at; the cursor continues toward older messages.
type ConversationPage =
    {
        snapshot: int64 option
        messages: MessageSnapshot list
        tasks: TaskSnapshot list
        cursor: string option
    }

type InputDraft = { input: string; text: string }

type ContextConsumerSnapshot =
    {
        label: string
        estimated_tokens: int64
    }

type ContextSpendSnapshot =
    {
        input: int64
        output: int64
        cache_read: int64
        cache_write: int64
    }

type CacheAuditSnapshot =
    {
        recorded_turns: int
        comparable_pairs: int
        latest_hit_rate: float option
        overall_hit_rate: float option
        total_usage: ContextSpendSnapshot
        estimated_prior_input_shortfall: int64
        notable_shortfalls: int
    }

type ContextBreakdownSnapshot =
    {
        context_window: int64
        reserved_output: int64
        usable_window: int64
        estimated_input: int64
        anchored_to_reported: bool
        system_instructions_tokens: int64
        builtin_tools_tokens: int64
        mcp_tools_tokens: int64
        user_tokens: int64
        assistant_tokens: int64
        tool_results_tokens: int64
        summary_and_notices_tokens: int64
        microcompacted_results: int
        image_parts: int
        cache_audit: CacheAuditSnapshot option
        spent: ContextSpendSnapshot
        top_consumers: ContextConsumerSnapshot list
    }

[<RequireQualifiedAccess>]
type HistoryReply =
    | InputDraft of draft: InputDraft
    | Context of breakdown: ContextBreakdownSnapshot
    | Conversation of page: ConversationPage
    | RecordText of slice: RecordTextSlice

module HistoryReply =
    let matches request reply =
        match request, reply with
        | HistoryReadView.InputDraft record, HistoryReply.InputDraft draft -> record.value = draft.input
        | HistoryReadView.Context, HistoryReply.Context _
        | HistoryReadView.Conversation _, HistoryReply.Conversation _ -> true
        | HistoryReadView.RecordText(record, field, range), HistoryReply.RecordText slice ->
            slice.record = record && slice.field = field && range.offset = slice.range_start
        | _ -> false
