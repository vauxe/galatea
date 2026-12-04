namespace Galatea.Agent

open System
open System.Text.Json
open System.Text.Json.Serialization

/// A task record. `output` names the file its output streams to, relative to the Session directory.
type TaskRecord =
    {
        id: TaskId
        session: SessionId
        turn: MessageId
        callId: string
        name: string
        arguments: string
        state: TaskState
        facts: TaskFacts option
        output: FileRef
        startedAt: DateTimeOffset option
        finishedAt: DateTimeOffset option
    }

/// What recovery does for one Session.
type RecoveryPlan =
    {
        settle: (TaskId * Outcome) list
        results: (string * TaskReply) list
        notices: (TaskId * Part list) list
    }

/// A client's request identity and a digest of its content. Redelivering the same identity with the
/// same digest returns the original message; a different digest is a conflict the caller reports.
type ClientRequest = { id: string; digest: string }

/// A message with its storage sequence. Sequences increase in arrival order across the store;
/// queued input has a sequence from its arrival but no place in the tree until it is attached.
type StoredMessage =
    {
        sequence: int64
        queued: bool
        message: Message
    }

type SessionSummaryRecord =
    {
        session: Session
        firstUserParts: Part list option
        lastActivityAt: DateTimeOffset
        unfinishedTasks: TaskRecord list
        todos: TodoItem list option
    }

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
    | Peer
    | Task
    | System

module internal MessageKind =
    let name =
        function
        | MessageKind.User -> "user"
        | MessageKind.Assistant -> "assistant"
        | MessageKind.Result -> "result"
        | MessageKind.Summary -> "summary"
        | MessageKind.Notice -> "notice"
        | MessageKind.Peer -> "peer"
        | MessageKind.Task -> "task"
        | MessageKind.System -> "system"

module internal MessageClassification =
    let kind =
        function
        | MessageBody.Input(Source.User, _) -> MessageKind.User
        | MessageBody.Input(Source.Peer _, _) -> MessageKind.Peer
        | MessageBody.Input(Source.Task _, _) -> MessageKind.Task
        | MessageBody.Assistant _ -> MessageKind.Assistant
        | MessageBody.Summary _ -> MessageKind.Summary
        | MessageBody.Input(Source.System _, _) -> MessageKind.System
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

module internal TaskFactsJson =
    let write (TaskFacts.Shell(exitCode, timedOut)) =
        Json.write
            {|
                kind = "shell"
                exitCode = exitCode
                timedOut = timedOut
            |}

    let read (text: string) =
        use doc = JsonDocument.Parse text
        let value = doc.RootElement

        let invalid () =
            raise (JsonException "Invalid stored shell task facts.")

        if
            value.ValueKind <> JsonValueKind.Object
            || Seq.length (value.EnumerateObject()) <> 3
        then
            invalid ()

        match value.TryGetProperty "kind", value.TryGetProperty "exitCode", value.TryGetProperty "timedOut" with
        | (true, kind), (true, code), (true, timedOut) when
            kind.ValueKind = JsonValueKind.String
            && kind.ValueEquals "shell"
            && (timedOut.ValueKind = JsonValueKind.True
                || timedOut.ValueKind = JsonValueKind.False)
            ->
            let exitCode =
                match code.ValueKind with
                | JsonValueKind.Null -> None
                | JsonValueKind.Number ->
                    match code.TryGetInt32() with
                    | true, n -> Some n
                    | _ -> invalid ()
                | _ -> invalid ()

            TaskFacts.Shell(exitCode, timedOut.GetBoolean())
        | _ -> invalid ()
