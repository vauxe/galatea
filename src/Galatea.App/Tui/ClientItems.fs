namespace Galatea.Tui

open System.Text.Json.Serialization
open Galatea.App.ResultWorkflow
open Galatea.Protocol

// Display values the client derives from stored messages and tasks. None of them travels on the protocol.

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ItemKind =
    | Context
    | User
    | Assistant
    | Reasoning
    | Shell
    | Tool
    | Message
    /// A compaction summary that starts the model's active context.
    | Summary
    | Notice

    member this.key =
        match this with
        | ItemKind.Context -> "context"
        | ItemKind.User -> "user"
        | ItemKind.Assistant -> "assistant"
        | ItemKind.Reasoning -> "reasoning"
        | ItemKind.Shell -> "shell"
        | ItemKind.Tool -> "tool"
        | ItemKind.Message -> "message"
        | ItemKind.Summary -> "summary"
        | ItemKind.Notice -> "notice"

    interface IWireValue<ItemKind> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<ItemKind> "is not a known item kind." value

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ItemState =
    | None
    | Complete
    | Returned
    | Settled
    | Admitted
    | Pending
    | Included
    | Running
    | Streaming
    | Sending
    | Sharing
    | Shared
    | LocalOnly
    | NotShared
    | Unconfirmed
    | Interrupted
    | Failed
    | Blocked
    | Waiting
    | Unknown
    | Refused
    | Indeterminate
    | NeedsAttention

    member this.key =
        match this with
        | ItemState.None -> ""
        | ItemState.Complete -> "complete"
        | ItemState.Returned -> "returned"
        | ItemState.Settled -> "settled"
        | ItemState.Admitted -> "admitted"
        | ItemState.Pending -> "pending"
        | ItemState.Included -> "included"
        | ItemState.Running -> "running"
        | ItemState.Streaming -> "streaming"
        | ItemState.Sending -> "sending"
        | ItemState.Sharing -> "sharing"
        | ItemState.Shared -> "shared"
        | ItemState.LocalOnly -> "local_only"
        | ItemState.NotShared -> "not_shared"
        | ItemState.Unconfirmed -> "unconfirmed"
        | ItemState.Interrupted -> "interrupted"
        | ItemState.Failed -> "failed"
        | ItemState.Blocked -> "blocked"
        | ItemState.Waiting -> "waiting"
        | ItemState.Unknown -> "unknown"
        | ItemState.Refused -> "refused"
        | ItemState.Indeterminate -> "indeterminate"
        | ItemState.NeedsAttention -> "needs_attention"

    interface IWireValue<ItemState> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<ItemState> "is not a known item state." value

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ContentAvailability =
    | Exact
    | Chunked
    | Provisional
    | Unavailable
    | Partial

    member this.key =
        match this with
        | ContentAvailability.Exact -> "exact"
        | ContentAvailability.Chunked -> "chunked"
        | ContentAvailability.Provisional -> "provisional"
        | ContentAvailability.Unavailable -> "unavailable"
        | ContentAvailability.Partial -> "partial"

    interface IWireValue<ContentAvailability> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<ContentAvailability> "is not a known content availability." value


[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type CallRunState =
    | Admitted
    | Running
    | Settled
    | Blocked

    member this.key =
        match this with
        | CallRunState.Admitted -> "admitted"
        | CallRunState.Running -> "running"
        | CallRunState.Settled -> "settled"
        | CallRunState.Blocked -> "blocked"

    interface IWireValue<CallRunState> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<CallRunState> "is not a known Call state." value


[<RequireQualifiedAccess>]
type CallTargetView =
    | Model
    | Compaction
    | Tool of name: string

    member this.name =
        match this with
        | CallTargetView.Model -> "model"
        | CallTargetView.Compaction -> "compact"
        | CallTargetView.Tool name -> name

    member this.isModel =
        match this with
        | CallTargetView.Model
        | CallTargetView.Compaction -> true
        | _ -> false


/// Review status belongs to the command; it does not describe process completion.
type ApprovalSnapshot =
    { reviewer: string
      status: string
      rationale: string }

module ApprovalSnapshot =
    let reviewerKeys = [ "model"; "user" ]

    let statusKeys =
        [ "reviewing"; "awaiting_user"; "approved"; "denied"; "failed"; "cancelled" ]

    let validate (path: string) (approval: ApprovalSnapshot) =
        let at = ReplyChecks.at path

        result {
            do! check (List.contains approval.reviewer reviewerKeys) (at "reviewer" + " is not a known reviewer.")

            do! check (List.contains approval.status statusKeys) (at "status" + " is not a known review status.")

            return approval
        }


/// The facts a client needs about a retained item. The host writes only the members that apply to it.
type ItemMetadata =
    { starts_turn: bool option
      included_inputs: string list option
      approval: ApprovalSnapshot option
      shell: ShellCapture option }

module ItemMetadata =
    let empty =
        { starts_turn = None
          included_inputs = None
          approval = None
          shell = None }

/// A neutral retained conversation item.
type HistoryItem =
    { id: string
      record: RecordId option
      session: string
      sequence: int64
      recorded_at_ms: int64
      kind: ItemKind
      label: string
      tool: string option
      text: string option
      state: ItemState option
      call: string option
      turn: string option

      source: string option
      parts: HistoryPart list
      part_count: int
      arguments: string option
      summary: ToolSummary option
      metadata: ItemMetadata option
      availability: ContentAvailability }

/// A model step or tool call as the client tracks it, derived from tasks and streamed steps.
type CallSnapshot =
    { session: string
      call: string
      target: CallTargetView
      state: CallRunState
      sequence: int64

      arguments: string option
      result: string option
      problem: string option
      summary: ToolSummary option
      approval: ApprovalSnapshot option }
