namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Serialization

/// Serialization of host-to-client messages.
/// An absent value (`None`) is an omitted member, never `null`; a member the host always writes keeps its value.
module HostJson =
    let options =
        let value = JsonSerializerOptions()
        value.DefaultIgnoreCondition <- JsonIgnoreCondition.WhenWritingNull
        value.MakeReadOnly true
        value

    let serialize (value: 'T) =
        JsonSerializer.Serialize(value, options)

    let serializeToNode (value: 'T) =
        JsonSerializer.SerializeToNode(value, options)

    let serializeToElement (value: 'T) =
        JsonSerializer.SerializeToElement(value, options)

    let serializeToUtf8Bytes (value: 'T) =
        JsonSerializer.SerializeToUtf8Bytes(value, options)

/// An opaque retained-record identity, distinct from a rendered entry key.
[<Struct; JsonConverter(typeof<WireValueConverter>)>]
type RecordId =
    private
    | RecordId of string

    member this.value = let (RecordId value) = this in value

    static member tryCreate value =
        if String.IsNullOrWhiteSpace value then
            Error "Record identity must not be empty."
        else
            Ok(RecordId value)

    /// For identities the caller already holds; an empty identity is a bug.
    static member create value =
        RecordId.tryCreate value |> Result.defaultWith (invalidArg (nameof value))

    interface IWireValue<RecordId> with
        member this.key = this.value
        static member parse value = RecordId.tryCreate value

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ItemKind =
    | Input
    | ToolResult
    | Context
    | User
    | Assistant
    | Reply
    | Reasoning
    | Shell
    | Tool
    | Model
    | Observation
    | Message
    | Control
    | System
    | Notice
    | Other of string

    member this.key =
        match this with
        | ItemKind.Context -> "context"
        | ItemKind.ToolResult -> "tool_result"
        | ItemKind.Input -> "input"
        | ItemKind.User -> "user"
        | ItemKind.Assistant -> "assistant"
        | ItemKind.Reply -> "reply"
        | ItemKind.Reasoning -> "reasoning"
        | ItemKind.Shell -> "shell"
        | ItemKind.Tool -> "tool"
        | ItemKind.Model -> "model"
        | ItemKind.Observation -> "observation"
        | ItemKind.Message -> "message"
        | ItemKind.Control -> "control"
        | ItemKind.System -> "system"
        | ItemKind.Notice -> "notice"
        | ItemKind.Other value -> value

    static member ofKey value =
        match value with
        | "context" -> ItemKind.Context
        | "tool_result" -> ItemKind.ToolResult
        | "input" -> ItemKind.Input
        | "user" -> ItemKind.User
        | "assistant" -> ItemKind.Assistant
        | "reply" -> ItemKind.Reply
        | "reasoning" -> ItemKind.Reasoning
        | "shell" -> ItemKind.Shell
        | "tool" -> ItemKind.Tool
        | "model" -> ItemKind.Model
        | "observation" -> ItemKind.Observation
        | "message" -> ItemKind.Message
        | "control" -> ItemKind.Control
        | "system" -> ItemKind.System
        | "notice" -> ItemKind.Notice
        | value -> ItemKind.Other value

    interface IWireValue<ItemKind> with
        member this.key = this.key
        static member parse value = Ok(ItemKind.ofKey value)

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ItemState =
    | None
    | Complete
    | Returned
    | Settled
    | Admitted
    | Pending
    | Included
    | Withdrawn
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
    | Other of string

    member this.key =
        match this with
        | ItemState.None -> ""
        | ItemState.Complete -> "complete"
        | ItemState.Returned -> "returned"
        | ItemState.Settled -> "settled"
        | ItemState.Admitted -> "admitted"
        | ItemState.Pending -> "pending"
        | ItemState.Included -> "included"
        | ItemState.Withdrawn -> "withdrawn"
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
        | ItemState.Other value -> value

    static member ofKey value =
        match value with
        | "" -> ItemState.None
        | "complete" -> ItemState.Complete
        | "returned" -> ItemState.Returned
        | "settled" -> ItemState.Settled
        | "admitted" -> ItemState.Admitted
        | "pending" -> ItemState.Pending
        | "included" -> ItemState.Included
        | "withdrawn" -> ItemState.Withdrawn
        | "running" -> ItemState.Running
        | "streaming" -> ItemState.Streaming
        | "sending" -> ItemState.Sending
        | "sharing" -> ItemState.Sharing
        | "shared" -> ItemState.Shared
        | "local_only" -> ItemState.LocalOnly
        | "not_shared" -> ItemState.NotShared
        | "unconfirmed" -> ItemState.Unconfirmed
        | "interrupted" -> ItemState.Interrupted
        | "failed" -> ItemState.Failed
        | "blocked" -> ItemState.Blocked
        | "waiting" -> ItemState.Waiting
        | "unknown" -> ItemState.Unknown
        | "refused" -> ItemState.Refused
        | "indeterminate" -> ItemState.Indeterminate
        | "needs_attention" -> ItemState.NeedsAttention
        | value -> ItemState.Other value

    interface IWireValue<ItemState> with
        member this.key = this.key
        static member parse value = Ok(ItemState.ofKey value)

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ContentAvailability =
    | Exact
    | Chunked
    | Provisional
    | Unavailable
    | Partial
    | Other of string

    member this.key =
        match this with
        | ContentAvailability.Exact -> "exact"
        | ContentAvailability.Chunked -> "chunked"
        | ContentAvailability.Provisional -> "provisional"
        | ContentAvailability.Unavailable -> "unavailable"
        | ContentAvailability.Partial -> "partial"
        | ContentAvailability.Other value -> value

    static member ofKey value =
        match value with
        | "exact" -> ContentAvailability.Exact
        | "chunked" -> ContentAvailability.Chunked
        | "provisional" -> ContentAvailability.Provisional
        | "unavailable" -> ContentAvailability.Unavailable
        | "partial" -> ContentAvailability.Partial
        | value -> ContentAvailability.Other value

    interface IWireValue<ContentAvailability> with
        member this.key = this.key
        static member parse value = Ok(ContentAvailability.ofKey value)

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ContentPartKind =
    | Text
    | Media
    | Reference
    | Other of string

    member this.key =
        match this with
        | ContentPartKind.Media -> "media"
        | ContentPartKind.Reference -> "reference"
        | ContentPartKind.Text -> "text"
        | ContentPartKind.Other value -> value

    static member ofKey value =
        match value with
        | "media" -> ContentPartKind.Media
        | "reference" -> ContentPartKind.Reference
        | "text" -> ContentPartKind.Text
        | value -> ContentPartKind.Other value

    interface IWireValue<ContentPartKind> with
        member this.key = this.key
        static member parse value = Ok(ContentPartKind.ofKey value)

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type SessionRunState =
    | Idle
    | Running
    | Runnable
    | Working
    | Paused
    | Stopped
    | Blocked
    | Ended
    | Waiting
    | Completed
    | Failed
    | Closed
    | Other of string

    member this.key =
        match this with
        | SessionRunState.Idle -> "idle"
        | SessionRunState.Running -> "running"
        | SessionRunState.Runnable -> "runnable"
        | SessionRunState.Working -> "working"
        | SessionRunState.Paused -> "paused"
        | SessionRunState.Stopped -> "stopped"
        | SessionRunState.Blocked -> "blocked"
        | SessionRunState.Ended -> "ended"
        | SessionRunState.Waiting -> "waiting"
        | SessionRunState.Completed -> "completed"
        | SessionRunState.Failed -> "failed"
        | SessionRunState.Closed -> "closed"
        | SessionRunState.Other value -> value

    /// The one mapping between Runtime Session states and wire states.
    static member ofRuntime(state: Galatea.Core.SessionState) =
        match state with
        | Galatea.Core.SessionState.Ended -> SessionRunState.Ended
        | Galatea.Core.SessionState.Blocked -> SessionRunState.Blocked
        | Galatea.Core.SessionState.Paused -> SessionRunState.Paused
        | Galatea.Core.SessionState.Stopped -> SessionRunState.Stopped
        | Galatea.Core.SessionState.Running -> SessionRunState.Running
        | Galatea.Core.SessionState.Runnable -> SessionRunState.Runnable
        | Galatea.Core.SessionState.Waiting -> SessionRunState.Waiting
        | Galatea.Core.SessionState.Idle -> SessionRunState.Idle

    /// Wire states without a Runtime counterpart have no Runtime state.
    member this.toRuntime =
        match this with
        | SessionRunState.Ended -> Some Galatea.Core.SessionState.Ended
        | SessionRunState.Blocked -> Some Galatea.Core.SessionState.Blocked
        | SessionRunState.Paused -> Some Galatea.Core.SessionState.Paused
        | SessionRunState.Stopped -> Some Galatea.Core.SessionState.Stopped
        | SessionRunState.Running -> Some Galatea.Core.SessionState.Running
        | SessionRunState.Runnable -> Some Galatea.Core.SessionState.Runnable
        | SessionRunState.Waiting -> Some Galatea.Core.SessionState.Waiting
        | SessionRunState.Idle -> Some Galatea.Core.SessionState.Idle
        | _ -> None

    static member ofKey value =
        match value with
        | "idle" -> SessionRunState.Idle
        | "running" -> SessionRunState.Running
        | "runnable" -> SessionRunState.Runnable
        | "working" -> SessionRunState.Working
        | "paused" -> SessionRunState.Paused
        | "stopped" -> SessionRunState.Stopped
        | "blocked" -> SessionRunState.Blocked
        | "ended" -> SessionRunState.Ended
        | "waiting" -> SessionRunState.Waiting
        | "completed" -> SessionRunState.Completed
        | "failed" -> SessionRunState.Failed
        | "closed" -> SessionRunState.Closed
        | value -> SessionRunState.Other value

    interface IWireValue<SessionRunState> with
        member this.key = this.key
        static member parse value = Ok(SessionRunState.ofKey value)

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type GoalRunState =
    | Active
    | Waiting
    | Completed
    | Failed
    | Cancelled
    | Verifying
    | Other of string

    member this.key =
        match this with
        | GoalRunState.Active -> "active"
        | GoalRunState.Waiting -> "waiting"
        | GoalRunState.Completed -> "completed"
        | GoalRunState.Failed -> "failed"
        | GoalRunState.Cancelled -> "cancelled"
        | GoalRunState.Verifying -> "verifying"
        | GoalRunState.Other value -> value

    static member ofKey value =
        match value with
        | "active" -> GoalRunState.Active
        | "waiting" -> GoalRunState.Waiting
        | "completed" -> GoalRunState.Completed
        | "failed" -> GoalRunState.Failed
        | "cancelled" -> GoalRunState.Cancelled
        | "verifying" -> GoalRunState.Verifying
        | value -> GoalRunState.Other value

    interface IWireValue<GoalRunState> with
        member this.key = this.key
        static member parse value = Ok(GoalRunState.ofKey value)

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type CallRunState =
    | Admitted
    | Running
    | Settled
    | Blocked
    | Other of string

    member this.key =
        match this with
        | CallRunState.Admitted -> "admitted"
        | CallRunState.Running -> "running"
        | CallRunState.Settled -> "settled"
        | CallRunState.Blocked -> "blocked"
        | CallRunState.Other value -> value

    static member ofKey value =
        match value with
        | "admitted" -> CallRunState.Admitted
        | "running" -> CallRunState.Running
        | "settled" -> CallRunState.Settled
        | "blocked" -> CallRunState.Blocked
        | value -> CallRunState.Other value

    interface IWireValue<CallRunState> with
        member this.key = this.key
        static member parse value = Ok(CallRunState.ofKey value)

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type RecordField =
    | Text
    | Arguments
    | Part of index: int

    member this.key =
        match this with
        | RecordField.Text -> "text"
        | RecordField.Arguments -> "arguments"
        | RecordField.Part index when index >= 0 -> "part:" + string index
        | RecordField.Part _ -> invalidOp "Part index is invalid."

    static member tryOfKey(value: string) =
        match value with
        | "text" -> Ok RecordField.Text
        | "arguments" -> Ok RecordField.Arguments
        | value when value.StartsWith("part:", StringComparison.Ordinal) ->
            match Int32.TryParse(value.Substring(5)) with
            | true, index when index >= 0 -> Ok(RecordField.Part index)
            | _ -> Error "Part index is invalid."
        | _ -> Error "Unknown record text field."


    interface IWireValue<RecordField> with
        member this.key = this.key
        static member parse value = RecordField.tryOfKey value

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type CaptureKind =
    | Diff
    | Message
    | Log
    | Text

    member this.key =
        match this with
        | CaptureKind.Diff -> "diff"
        | CaptureKind.Message -> "message"
        | CaptureKind.Log -> "log"
        | CaptureKind.Text -> "text"

    static member tryOfKey =
        function
        | "diff" -> Some CaptureKind.Diff
        | "message" -> Some CaptureKind.Message
        | "log" -> Some CaptureKind.Log
        | "text" -> Some CaptureKind.Text
        | _ -> None


    interface IWireValue<CaptureKind> with
        member this.key = this.key

        static member parse value =
            CaptureKind.tryOfKey value
            |> Option.map Ok
            |> Option.defaultValue (Error "Unknown CaptureKind.")

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type DiffComparison =
    | HeadToIndex
    | IndexToWorkingTree
    | EmptyToWorkingTree

    member this.key =
        match this with
        | DiffComparison.HeadToIndex -> "HEAD to index"
        | DiffComparison.IndexToWorkingTree -> "index to working tree"
        | DiffComparison.EmptyToWorkingTree -> "empty to working tree"

    static member tryOfKey =
        function
        | "HEAD to index" -> Some DiffComparison.HeadToIndex
        | "index to working tree" -> Some DiffComparison.IndexToWorkingTree
        | "empty to working tree" -> Some DiffComparison.EmptyToWorkingTree
        | _ -> None


    interface IWireValue<DiffComparison> with
        member this.key = this.key

        static member parse value =
            DiffComparison.tryOfKey value
            |> Option.map Ok
            |> Option.defaultValue (Error "Unknown DiffComparison.")

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type SearchHitKind =
    | File
    | Directory
    | Text

    member this.key =
        match this with
        | SearchHitKind.File -> "File"
        | SearchHitKind.Directory -> "Directory"
        | SearchHitKind.Text -> "Text"

    static member tryOfKey =
        function
        | "File" -> Some SearchHitKind.File
        | "Directory" -> Some SearchHitKind.Directory
        | "Text" -> Some SearchHitKind.Text
        | _ -> None


    interface IWireValue<SearchHitKind> with
        member this.key = this.key

        static member parse value =
            SearchHitKind.tryOfKey value
            |> Option.map Ok
            |> Option.defaultValue (Error "Unknown SearchHitKind.")

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ProviderKind =
    | Stub
    | Responses
    | Chat
    | Anthropic
    | ChatGpt
    | DeepSeekChat
    | DeepSeekResponses

    member this.key =
        match this with
        | ProviderKind.Stub -> "stub"
        | ProviderKind.Responses -> "openai-responses"
        | ProviderKind.Chat -> "openai-chat"
        | ProviderKind.Anthropic -> "anthropic"
        | ProviderKind.ChatGpt -> "openai-chatgpt"
        | ProviderKind.DeepSeekChat -> "deepseek-chat"
        | ProviderKind.DeepSeekResponses -> "deepseek-responses"

    static member tryParse =
        function
        | "stub" -> Ok ProviderKind.Stub
        | "openai-responses" -> Ok ProviderKind.Responses
        | "openai-chat" -> Ok ProviderKind.Chat
        | "anthropic" -> Ok ProviderKind.Anthropic
        | "openai-chatgpt" -> Ok ProviderKind.ChatGpt
        | "deepseek-chat" -> Ok ProviderKind.DeepSeekChat
        | "deepseek-responses" -> Ok ProviderKind.DeepSeekResponses
        | _ -> Error "Unknown model dialect."


    interface IWireValue<ProviderKind> with
        member this.key = this.key
        static member parse value = ProviderKind.tryParse value

/// Names remain open for tools. Legacy snapshots without a category remain unclassified.
[<RequireQualifiedAccess>]
type CallTargetView =
    | Model
    | Compaction
    | Tool of name: string
    | Unclassified of name: string

    member this.name =
        match this with
        | CallTargetView.Model -> "model"
        | CallTargetView.Compaction -> "compact"
        | CallTargetView.Tool name
        | CallTargetView.Unclassified name -> name

    member this.isModel =
        match this with
        | CallTargetView.Model
        | CallTargetView.Compaction -> true
        | _ -> false

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type CapabilityKind =
    | Tool
    | Skill
    | Mcp
    | Other of string

    member this.key =
        match this with
        | CapabilityKind.Tool -> "tool"
        | CapabilityKind.Skill -> "skill"
        | CapabilityKind.Mcp -> "mcp"
        | CapabilityKind.Other value -> value

    static member ofKey =
        function
        | "tool" -> CapabilityKind.Tool
        | "skill" -> CapabilityKind.Skill
        | "mcp" -> CapabilityKind.Mcp
        | value -> CapabilityKind.Other value

    interface IWireValue<CapabilityKind> with
        member this.key = this.key
        static member parse value = Ok(CapabilityKind.ofKey value)

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ActivationState =
    | Activated
    | Notice
    | Unavailable
    | Other of string

    member this.key =
        match this with
        | ActivationState.Activated -> "activated"
        | ActivationState.Notice -> "notice"
        | ActivationState.Unavailable -> "unavailable"
        | ActivationState.Other value -> value

    static member ofKey =
        function
        | "activated" -> ActivationState.Activated
        | "notice" -> ActivationState.Notice
        | "unavailable" -> ActivationState.Unavailable
        | value -> ActivationState.Other value

    interface IWireValue<ActivationState> with
        member this.key = this.key
        static member parse value = Ok(ActivationState.ofKey value)
