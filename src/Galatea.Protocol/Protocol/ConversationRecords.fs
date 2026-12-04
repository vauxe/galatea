namespace Galatea.Protocol

open System.Text.Json.Serialization
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type OriginKind =
    | Session
    | Group

    member this.key = WireValues.key this

    interface IWireValue<OriginKind> with
        member this.key = this.key

        static member parse value =
            WireValues.tryParse<OriginKind> value |> ofOption "Invalid OriginKind."



[<RequireQualifiedAccess>]
type InputSource =
    | User
    | Peer of origin_kind: OriginKind * id: string
    | Task of task: string
    | System of name: string

[<RequireQualifiedAccess>]
type HistoryPart =
    | Text of text: string
    | Image of reference: string * media_type: string * byte_length: int64 option
    | Saved of reference: string * preview: string * byte_length: int64 option

/// How a tool call ended.
[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type OutcomeKind =
    | Returned
    | Failed
    | Denied
    /// Never started, or stopped before it started.
    | Cancelled
    /// Started, but its result was not observed.
    | Unknown

    member this.key = WireValues.key this

    interface IWireValue<OutcomeKind> with
        member this.key = this.key

        static member parse value =
            WireValues.tryParse<OutcomeKind> value |> ofOption "is not a known outcome."

/// One tool call as the model issued it. `subject` is what the call acts on, extracted by its tool for display.
/// `arguments` is cut at the record text limit when `arguments_complete` is false.
type CallRecord =
    {
        id: string
        name: string
        arguments: string
        arguments_complete: bool
        subject: string option
    }

type TextPreview = { text: string; complete: bool }

/// The capped preview of a finished tool call.
type OutcomeRecord =
    {
        kind: OutcomeKind
        text: string
        complete: bool
        diff: TextPreview option
        summary: string option
    }

[<RequireQualifiedAccess>]
type ToolReply =
    | Finished of outcome: OutcomeRecord
    | Started of task: string

type PartsPreview =
    {
        parts: HistoryPart list
        part_count: int
        complete: bool
    }

[<RequireQualifiedAccess>]
type MessageContent =
    | Input of source: InputSource * content: PartsPreview * queued: bool
    | Assistant of content: PartsPreview * reasoning: string option * tool_calls: CallRecord list
    | Result of call_id: string * reply: ToolReply
    | Summary of content: TextPreview
    | Notice of content: TextPreview

type MessageSnapshot =
    {
        session: string
        id: string
        parent: string option
        sequence: int64
        body: MessageContent
    }

    [<JsonIgnore>]
    member this.queued =
        match this.body with
        | MessageContent.Input(_, _, queued) -> queued
        | _ -> false

[<RequireQualifiedAccess>]
type TaskRunState =
    | Pending
    | Waiting
    | Running
    | Done of outcome: OutcomeRecord

    member this.settled =
        match this with
        | TaskRunState.Done _ -> true
        | _ -> false

[<RequireQualifiedAccess>]
type TaskFactsSnapshot = Shell of exit_code: int option * timed_out: bool

type TaskSnapshot =
    {
        session: string
        id: string
        call_id: string
        name: string
        arguments: string
        state: TaskRunState
        facts: TaskFactsSnapshot option
        started_at_ms: int64 option
        summary: ToolSummary
    }
