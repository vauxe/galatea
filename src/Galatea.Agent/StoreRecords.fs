namespace Galatea.Agent

open System
open System.Text.Json

/// A task record. `output` names the file its output streams to, relative to the Session directory.
type TaskRecord<'State> =
    {
        id: TaskId
        session: SessionId
        turn: MessageId
        callId: string
        name: string
        arguments: string
        state: 'State
        facts: TaskFacts option
        output: FileRef
        startedAt: DateTimeOffset option
        finishedAt: DateTimeOffset option
    }

type TaskRecord = TaskRecord<TaskState>
type ActiveTaskRecord = TaskRecord<ActiveTaskState>

module internal TaskRecord =
    let private mapState change (task: TaskRecord<_>) : TaskRecord<_> =
        {
            id = task.id
            session = task.session
            turn = task.turn
            callId = task.callId
            name = task.name
            arguments = task.arguments
            state = change task.state
            facts = task.facts
            output = task.output
            startedAt = task.startedAt
            finishedAt = task.finishedAt
        }

    let toTask task = mapState TaskState.Active task

    let tryActive (task: TaskRecord) : ActiveTaskRecord option =
        match task.state with
        | TaskState.Active state -> Some(mapState (fun _ -> state) task)
        | TaskState.Done _ -> None

/// Display state derived from the Session, its tasks, and its loop. It is never stored.
[<RequireQualifiedAccess>]
type SessionState =
    | Idle
    | Running
    | WaitingForUser of TaskId list
    | Closed


module SessionState =
    let internal fromActivity closed running waiting =
        if closed then
            SessionState.Closed
        elif not (List.isEmpty waiting) then
            SessionState.WaitingForUser waiting
        elif running then
            SessionState.Running
        else
            SessionState.Idle

    let internal fromTasks closed stepping (tasks: (TaskId * ActiveTaskState) list) =
        let waiting =
            tasks
            |> List.choose (fun (id, state) -> if ActiveTaskState.isWaiting state then Some id else None)

        let active =
            tasks
            |> List.exists (fun (_, state) ->
                state = ActiveTaskState.Running
                || state = ActiveTaskState.Pending
                || state = ActiveTaskState.Approved)

        fromActivity closed (active || stepping) waiting

    let derive (session: Session) (tasks: ActiveTaskRecord list) stepping =
        fromTasks session.closed stepping (tasks |> List.map (fun task -> task.id, task.state))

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
        unfinishedTasks: ActiveTaskRecord list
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

module internal TaskFactsJson =
    let write (TaskFacts.Shell(exitCode, timedOut)) =
        JsonOutput.fields
            [
                "exitCode", JsonOutput.optional (int64 >> JsonOutput.number) exitCode
                "kind", JsonOutput.text "shell"
                "timedOut", JsonOutput.boolean timedOut
            ]
        |> JsonOutput.render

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
