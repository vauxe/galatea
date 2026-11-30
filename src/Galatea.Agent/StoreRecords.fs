namespace Galatea.Agent

open System
open System.Text.Json
open System.Text.Json.Serialization

/// A task record. `output` names the file its output streams to, relative to the Session directory.
type TaskRecord =
    { id: TaskId
      session: SessionId
      turn: MessageId
      callId: string
      name: string
      arguments: string
      state: TaskState
      output: FileRef
      startedAt: DateTimeOffset option
      finishedAt: DateTimeOffset option }

/// What recovery does for one Session.
type RecoveryPlan =
    { settle: (TaskId * Outcome) list
      results: (string * TaskReply) list
      notices: (TaskId * Part list) list }

/// A client's request identity and a digest of its content. Redelivering the same identity with the
/// same digest returns the original message; a different digest is a conflict the caller reports.
type ClientRequest = { id: string; digest: string }

/// A message with its storage sequence. Sequences increase in arrival order across the store;
/// queued input has a sequence from its arrival but no place in the tree until it is attached.
type StoredMessage =
    { sequence: int64
      queued: bool
      message: Message }

type SessionSummaryRecord =
    { session: Session
      firstUserParts: Part list option
      lastActivityAt: DateTimeOffset
      unfinishedTasks: TaskRecord list
      todos: TodoItem list option }

module internal StoredTodo =
    let ofBody =
        function
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Returned parts)) ->
            parts
            |> List.tryPick (function
                | Part.TodoList items -> Some items
                | _ -> None)
        | _ -> None

[<RequireQualifiedAccess>]
type MessageKind =
    | User
    | Assistant
    | Result
    | Summary
    | Notice
    | Agent
    | Task
    | Harness

module internal MessageKind =
    let name =
        function
        | MessageKind.User -> "user"
        | MessageKind.Assistant -> "assistant"
        | MessageKind.Result -> "result"
        | MessageKind.Summary -> "summary"
        | MessageKind.Notice -> "notice"
        | MessageKind.Agent -> "agent"
        | MessageKind.Task -> "task"
        | MessageKind.Harness -> "harness"

module internal MessageClassification =
    let kind =
        function
        | MessageBody.Input(Source.User, _) -> MessageKind.User
        | MessageBody.Input(Source.Agent _, _) -> MessageKind.Agent
        | MessageBody.Input(Source.Task _, _) -> MessageKind.Task
        | MessageBody.Assistant _ -> MessageKind.Assistant
        | MessageBody.Summary _ -> MessageKind.Summary
        | MessageBody.Input(Source.Harness _, _) -> MessageKind.Harness
        | MessageBody.Result _ -> MessageKind.Result
        | MessageBody.Notice _ -> MessageKind.Notice

    let hasError =
        function
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Failed _ | Outcome.Denied _ | Outcome.Unknown _)) -> true
        | _ -> false

module internal StorePath =
    let resultCallId = "$." + nameof MessageBody.Result + "[0]"

    let assistantModel =
        "$."
        + nameof MessageBody.Assistant
        + "[0]."
        + nameof Unchecked.defaultof<AssistantTurn>.model

    let assistantUsage =
        "$."
        + nameof MessageBody.Assistant
        + "[0]."
        + nameof Unchecked.defaultof<AssistantTurn>.usage

module internal Json =
    let options =
        let options = JsonSerializerOptions()

        JsonFSharpOptions.Default().WithUnionExternalTag().WithUnionUnwrapFieldlessTags().AddToJsonSerializerOptions
            options

        options

    let write value =
        JsonSerializer.Serialize(value, options)

    let read<'T> (text: string) =
        match JsonSerializer.Deserialize(text, typeof<'T>, options) with
        | null -> raise (JsonException "A stored value is null.")
        | value -> unbox<'T> value
