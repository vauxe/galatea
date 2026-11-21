namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.App.Common.ResultWorkflow

/// The kinds of stored messages, as the agent core records them.
[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type MessageKind =
    /// User, agent, task, or harness input.
    | Input
    /// A model turn: text, optional reasoning, and tool calls.
    | Assistant
    /// The reply paired with one tool call: a finished outcome or a started task.
    | Result
    /// A compaction boundary; the model's context starts here.
    | Summary
    /// A harness notice, such as a stopped step or a spent budget.
    | Notice

    member this.key =
        match this with
        | MessageKind.Input -> "input"
        | MessageKind.Assistant -> "assistant"
        | MessageKind.Result -> "result"
        | MessageKind.Summary -> "summary"
        | MessageKind.Notice -> "notice"

    interface IWireValue<MessageKind> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<MessageKind> "is not a known message kind." value

/// A task's lifecycle as the agent core records it.
[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type TaskRunState =
    | Pending
    /// A permission prompt is open.
    | Waiting
    | Running
    | Done

    member this.key =
        match this with
        | TaskRunState.Pending -> "pending"
        | TaskRunState.Waiting -> "waiting"
        | TaskRunState.Running -> "running"
        | TaskRunState.Done -> "done"

    interface IWireValue<TaskRunState> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<TaskRunState> "is not a known task state." value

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

    member this.key =
        match this with
        | OutcomeKind.Returned -> "returned"
        | OutcomeKind.Failed -> "failed"
        | OutcomeKind.Denied -> "denied"
        | OutcomeKind.Cancelled -> "cancelled"
        | OutcomeKind.Unknown -> "unknown"

    interface IWireValue<OutcomeKind> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<OutcomeKind> "is not a known outcome." value

/// One tool call as the model issued it. `subject` is what the call acts on, extracted by its tool for display.
/// `arguments` is cut at the record text limit when `arguments_complete` is false.
type CallRecord =
    { id: string
      name: string
      arguments: string
      arguments_complete: bool
      subject: string option }

/// A finished tool call. `text` is cut at the record text limit when `complete` is false; returned parts follow the
/// message part rules.
type OutcomeRecord =
    { kind: OutcomeKind
      text: string
      parts: HistoryPart list
      complete: bool }

/// One stored message. Members that do not apply to its `kind` are absent. Text members are cut at the record
/// text limit when `complete` is false; `record_text` reads the full text by the message ID.
type MessageSnapshot =
    {
        session: string
        id: string
        parent: string option
        sequence: int64
        at_ms: int64
        /// Accepted input that joins the conversation at the end of the running step.
        queued: bool
        kind: MessageKind
        /// The producer of input: `user`, `agent:<session>`, `task:<task>`, or `harness:<name>`.
        source: string option
        parts: HistoryPart list
        part_count: int
        /// The text of a summary or notice.
        text: string option
        reasoning: string option
        tool_calls: CallRecord list
        /// The model that produced an assistant turn.
        model: string option
        /// The tool call a result replies to.
        call_id: string option
        /// A result's finished outcome.
        outcome: OutcomeRecord option
        /// A result's started background task.
        task: string option
        complete: bool
    }

/// One task: a tool invocation or child agent. `output` names its output file in the Session directory.
type TaskSnapshot =
    { session: string
      id: string
      call_id: string
      name: string
      arguments: string
      state: TaskRunState
      outcome: OutcomeRecord option
      output: string
      started_at_ms: int64 option
      finished_at_ms: int64 option
      summary: ToolSummary }

module ConversationRecords =
    open ReplyChecks

    let private outcome (path: string) (value: OutcomeRecord) =
        check (value.parts.Length <= 32) (at path "parts" + " has too many parts.")
        |> Result.map (fun () -> value)

    /// Validates kind-specific members of a decoded message. Error paths start at `path`.
    let validateMessage (path: string) (message: MessageSnapshot) =
        let present name value =
            check (Option.isSome value) (at path name + " is required for this message kind.")

        let absent name value =
            check (Option.isNone value) (at path name + " does not apply to this message kind.")

        result {
            let! _ = nonBlank path "session" message.session
            let! _ = nonBlank path "id" message.id
            let! _ = nonnegative path "sequence" message.sequence
            do! check (message.part_count >= message.parts.Length) (at path "part_count" + " is less than the parts.")

            match message.kind with
            | MessageKind.Input -> do! present "source" message.source
            | MessageKind.Assistant -> do! present "model" message.model
            | MessageKind.Result ->
                do! present "call_id" message.call_id

                do!
                    check
                        (message.outcome.IsSome <> message.task.IsSome)
                        (at path "outcome" + " or a started task, exactly one, is required for a result.")
            | MessageKind.Summary
            | MessageKind.Notice -> do! present "text" message.text

            if message.kind <> MessageKind.Assistant then
                do! check message.tool_calls.IsEmpty (at path "tool_calls" + " apply only to an assistant turn.")
                do! absent "reasoning" message.reasoning

            let! _ = message.outcome |> traverseOption (outcome (at path "outcome"))
            return message
        }

    /// Validates a decoded task. Error paths start at `path`.
    let validateTask (path: string) (task: TaskSnapshot) =
        result {
            let! _ = nonBlank path "session" task.session
            let! _ = nonBlank path "id" task.id

            do!
                check
                    ((task.state = TaskRunState.Done) = task.outcome.IsSome)
                    (at path "outcome" + " is present exactly when the task is done.")

            let! _ = task.outcome |> traverseOption (outcome (at path "outcome"))
            return task
        }

    let decodeMessage (root: JsonElement) =
        wire<MessageSnapshot> "$" root |> Result.bind (validateMessage "$")

    let decodeTask (root: JsonElement) =
        wire<TaskSnapshot> "$" root |> Result.bind (validateTask "$")
