namespace Galatea.Agent

open System

type SessionId = SessionId of string
type MessageId = MessageId of string
type TaskId = TaskId of string

/// A file stored under a Session directory, named relative to that directory.
type FileRef = FileRef of string

/// Who produced an input. The model sees this provenance with the content.
[<RequireQualifiedAccess>]
type Source =
    | User
    | Agent of SessionId
    | Task of TaskId
    | Harness of string

[<RequireQualifiedAccess>]
type TodoStatus =
    | Pending
    | InProgress
    | Done
    | Skipped
    | Failed

module TodoStatus =
    let key =
        function
        | TodoStatus.Pending -> "pending"
        | TodoStatus.InProgress -> "in_progress"
        | TodoStatus.Done -> "done"
        | TodoStatus.Skipped -> "skipped"
        | TodoStatus.Failed -> "failed"

    let internal parse =
        function
        | "pending" -> Some TodoStatus.Pending
        | "in_progress" -> Some TodoStatus.InProgress
        | "done" -> Some TodoStatus.Done
        | "skipped" -> Some TodoStatus.Skipped
        | "failed" -> Some TodoStatus.Failed
        | _ -> None

type TodoItem = { title: string; status: TodoStatus }

module TodoItem =
    let confirmation (items: TodoItem list) =
        if items.IsEmpty then
            "Todo list cleared."
        else
            "Todo list updated."

[<RequireQualifiedAccess>]
type Part =
    | Text of string
    | Image of FileRef * mediaType: string
    /// Output too large to inline: a preview for the model and the saved full text.
    | Saved of FileRef * preview: string
    | Diff of preview: string * saved: FileRef option
    | TodoList of TodoItem list

/// One tool call as the provider issued it.
type ToolCall =
    { id: string
      name: string
      arguments: string }

[<RequireQualifiedAccess>]
type Outcome =
    | Returned of Part list
    | Failed of string
    | Denied of string
    /// Never started, or stopped before it started.
    | Cancelled
    /// Started, but its result was not observed.
    | Unknown of string

[<RequireQualifiedAccess>]
type TaskState =
    | Pending
    | Approved
    | WaitingForPermission of directory: string
    | WaitingForAnswer
    | Running
    | Done of Outcome

module TaskState =
    let isWaiting =
        function
        | TaskState.WaitingForPermission _
        | TaskState.WaitingForAnswer -> true
        | _ -> false

[<RequireQualifiedAccess>]
type StopReason =
    | Natural
    | ToolUse
    | OutputLimit
    | ContextLimit
    | Other of string

/// Token counts as providers report them. `input` counts all input tokens, including cached
/// ones; `cacheRead` and `cacheWrite` are subsets of it.
type Usage =
    { input: int64
      output: int64
      cacheRead: int64
      cacheWrite: int64 }

module Usage =
    let zero =
        { input = 0L
          output = 0L
          cacheRead = 0L
          cacheWrite = 0L }

    let add a b =
        { input = a.input + b.input
          output = a.output + b.output
          cacheRead = a.cacheRead + b.cacheRead
          cacheWrite = a.cacheWrite + b.cacheWrite }

    /// Tokens charged against a Session budget.
    let spent usage = usage.input + usage.output

type AssistantTurn =
    {
        model: string
        parts: Part list
        calls: ToolCall list
        reasoning: string option
        /// Provider replay data, opaque to the core.
        native: string option
        usage: Usage
        stop: StopReason
    }

[<RequireQualifiedAccess>]
type internal TurnCompletion =
    | Natural
    | ToolBatch
    | Incomplete of string

module internal AssistantTurn =
    let completion (turn: AssistantTurn) =
        match turn.stop, turn.calls with
        | StopReason.Natural, [] -> TurnCompletion.Natural
        | StopReason.ToolUse, _ :: _ -> TurnCompletion.ToolBatch
        | StopReason.Natural, _ -> TurnCompletion.Incomplete "the model reported a natural stop with tool calls"
        | StopReason.ToolUse, [] -> TurnCompletion.Incomplete "the model reported tool use without calls"
        | StopReason.OutputLimit, _ -> TurnCompletion.Incomplete "the model reached the output limit"
        | StopReason.ContextLimit, _ -> TurnCompletion.Incomplete "the model reached the context limit"
        | StopReason.Other reason, _ -> TurnCompletion.Incomplete reason

    let prepare turn =
        let completion = completion turn

        match completion with
        | TurnCompletion.Incomplete reason ->
            { turn with
                calls = []
                native = None
                stop =
                    if turn.stop = StopReason.Natural then
                        StopReason.Other reason
                    else
                        turn.stop },
            completion
        | _ -> turn, completion

    let incompleteNotice reason =
        "The model turn stopped incomplete: " + reason + "."

/// The reply paired with a tool call before the next model request.
[<RequireQualifiedAccess>]
type TaskReply =
    /// The task completed within its inline wait.
    | Finished of Outcome
    /// The task continues in the background; a notification follows its completion.
    | Started of TaskId * output: FileRef

[<RequireQualifiedAccess>]
type MessageBody =
    | Input of Source * Part list
    | Assistant of AssistantTurn
    | Result of callId: string * TaskReply
    /// A compaction boundary. Context starts here.
    | Summary of string
    | Notice of string

type Message =
    { id: MessageId
      session: SessionId
      parent: MessageId option
      at: DateTimeOffset
      body: MessageBody }

[<RequireQualifiedAccess>]
type PermissionMode =
    | Plan
    | Auto
    | Ask
    | Bypass

type Settings =
    { providerProfile: string option
      instructions: string option
      model: string
      effort: string option
      directory: string
      tools: Set<string>
      mode: PermissionMode }

[<RequireQualifiedAccess>]
type SessionLineage =
    | Root of selector: string option
    | Child of parent: SessionId * root: SessionId * workspaceWrite: bool

type Session =
    { id: SessionId
      lineage: SessionLineage
      title: string option
      head: MessageId option
      settings: Settings
      spent: Usage
      budget: int64 option
      closed: bool
      createdAt: DateTimeOffset }

    member this.parent =
        match this.lineage with
        | SessionLineage.Root _ -> None
        | SessionLineage.Child(parent, _, _) -> Some parent

    member this.root =
        match this.lineage with
        | SessionLineage.Root _ -> this.id
        | SessionLineage.Child(_, root, _) -> root

    member this.selector =
        match this.lineage with
        | SessionLineage.Root selector -> selector
        | SessionLineage.Child _ -> None

    member this.workspaceWrite =
        match this.lineage with
        | SessionLineage.Root _ -> false
        | SessionLineage.Child(_, _, writable) -> writable

module internal BuiltInTool =
    [<Literal>]
    let Agent = "agent"

    [<Literal>]
    let AgentSend = "agent_send"

    [<Literal>]
    let TaskStop = "task_stop"

    [<Literal>]
    let AskUser = "ask_user"

    [<Literal>]
    let SessionQuery = "session_query"

    [<Literal>]
    let Todo = "todo"

module internal TextBoundary =
    let beforeSurrogatePair (text: string) index =
        if index > 0 && index < text.Length && Char.IsSurrogatePair(text, index - 1) then
            index - 1
        else
            index

    let prefix limit (text: string) =
        text.Substring(0, beforeSurrogatePair text (min limit text.Length))

/// Display state derived from the Session, its tasks, and its loop. It is never stored.
[<RequireQualifiedAccess>]
type SessionState =
    | Idle
    | Running
    | WaitingForUser of TaskId list
    | Closed
