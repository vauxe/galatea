namespace Galatea.Runtime

open Galatea.Core

/// Bounded estimate captured when a model request is dispatched.
type internal RequestDiagnostics =
    { estimator: string
      input: ContextEstimate
      output_allowance: int64
      conversation_items: int
      native_envelopes: int }

/// Outcome of a compaction attempt, shown by model diagnostics.
type internal CompactionResult =
    { status: string
      failure: string option
      summary_utf8_bytes: int option
      estimated_input_tokens_after: int64 option
      retained_user_items: int list option
      retained_user_items_more: bool option
      retained_user_count: int option }

/// Typed view of `entries.metadata`. Field names are the stored JSON members that SQL paths name.
[<RequireQualifiedAccess>]
type internal EntryMetadata =
    { digest: string
      byteLength: int64
      source: string option
      parent: CallId option
      name: string
      coveredThrough: int64 option
      history_count: int64 option }

/// Typed view of `calls.metadata`. Members after `name` change as authorization proceeds.
[<RequireQualifiedAccess>]
type internal CallMetadata =
    { digest: string
      byteLength: int64
      parent: CallId option
      name: string
      purpose: string option
      approval: ToolApproval option
      approval_host: string option
      answer_entry: EntryId option
      review_revision: string option
      review_call: CallId option
      execution_call: CallId option
      tool_authority: ToolAuthorization option
      authorization_source: CallId option
      host_workspace: string option
      host_launch: CallId option }

/// Typed view of `observations.metadata`.
[<RequireQualifiedAccess>]
type internal ObservationMetadata =
    { digest: string
      byteLength: int64
      parent: CallId
      name: string
      outcome: string option
      usage: ModelUsage
      startedAt: Instant option
      completedAt: Instant option
      request_diagnostics: RequestDiagnostics option
      compaction_result: CompactionResult option }
