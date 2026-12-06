namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

[<RequireQualifiedAccess>]
type ToolIdentity =
    | Unspecified
    | ReadFile
    | LoadSkill
    | FetchWeb
    | Mcp of string
    | Other of string

    member this.name =
        match this with
        | ToolIdentity.Unspecified -> ""
        | ToolIdentity.ReadFile -> "read"
        | ToolIdentity.LoadSkill -> "skill"
        | ToolIdentity.FetchWeb -> "web_fetch"
        | ToolIdentity.Mcp name
        | ToolIdentity.Other name -> name

module ToolIdentity =
    let ofName name =
        match name with
        | "read" -> ToolIdentity.ReadFile
        | "skill" -> ToolIdentity.LoadSkill
        | "web_fetch" -> ToolIdentity.FetchWeb
        | name when
            name.StartsWith("mcp_", StringComparison.Ordinal)
            || name.StartsWith("mcp/", StringComparison.Ordinal)
            ->
            ToolIdentity.Mcp name
        | name -> ToolIdentity.Other name

[<RequireQualifiedAccess>]
type NoticeDisposition =
    | Failure
    | Interrupted

module NoticeDisposition =
    let ofText =
        function
        | "Interrupted."
        | "Compaction interrupted." -> NoticeDisposition.Interrupted
        | _ -> NoticeDisposition.Failure

module ClientLimits =
    /// Maximum UTF-8 bytes in one message's inline text, including context-only messages.
    let maxMessageUtf8Bytes = 65_536L

    let internal inlineChars = Galatea.ContentLimits.inlineChars

    let maxFocusUtf8Bytes = 4_096

    let maxInstructionsUtf8Bytes = 65_536

    let internal recordPartPreviewUtf8Bytes = 4_096L
    let internal recordReasoningPreviewUtf8Bytes = 16_384L

    let maxObjectUtf8Bytes = 1_048_576

    /// Reply payload budget, leaving group within `maxObjectUtf8Bytes` for the notification envelope.
    let maxReplyUtf8Bytes = 900_000

    let internal maxToolNames = 4096

    let requestPreviewPageSize = 64

    /// Maximum UTF-8 bytes in one approval or user question prompt.
    let maxQuestionUtf8Bytes = 32_768

/// An opaque retained-record identity, distinct from a rendered entry key.
[<Struct>]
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


[<RequireQualifiedAccess>]
/// A Session's display state: idle, running a step or task, waiting for a permission answer, or closed.
type SessionRunState =
    | Idle
    | Running
    | Waiting
    | Closed

    member this.key =
        match this with
        | SessionRunState.Idle -> "idle"
        | SessionRunState.Running -> "running"
        | SessionRunState.Waiting -> "waiting"
        | SessionRunState.Closed -> "closed"

    static member internal ofWireKey =
        function
        | "idle" -> Some SessionRunState.Idle
        | "running" -> Some SessionRunState.Running
        | "waiting" -> Some SessionRunState.Waiting
        | "closed" -> Some SessionRunState.Closed
        | _ -> None

    static member internal tryOfKey value = SessionRunState.ofWireKey value


/// How a Session's tool calls are permitted: the same modes as the agent core and `permissions.mode`.
[<RequireQualifiedAccess>]
type SessionPermissionMode =
    | Auto
    | Ask
    | Plan
    | Bypass

    member this.key =
        match this with
        | SessionPermissionMode.Auto -> "auto"
        | SessionPermissionMode.Ask -> "ask"
        | SessionPermissionMode.Plan -> "plan"
        | SessionPermissionMode.Bypass -> "bypass"

    static member internal ofWireKey =
        function
        | "auto" -> Some SessionPermissionMode.Auto
        | "ask" -> Some SessionPermissionMode.Ask
        | "plan" -> Some SessionPermissionMode.Plan
        | "bypass" -> Some SessionPermissionMode.Bypass
        | _ -> None

    static member tryOfKey value = SessionPermissionMode.ofWireKey value


[<Struct>]
type PartIndex =
    private
    | PartIndex of int

    member this.value = let (PartIndex value) = this in value

    static member tryCreate value =
        if value < 0 then
            Error "Part index must be nonnegative."
        else
            Ok(PartIndex value)

    static member internal create value =
        PartIndex.tryCreate value |> Result.defaultWith (invalidArg (nameof value))

[<RequireQualifiedAccess>]
type RecordField =
    | Text
    | Reasoning
    | Arguments
    | Diff
    | Part of PartIndex

    member this.key =
        match this with
        | RecordField.Text -> "text"
        | RecordField.Reasoning -> "reasoning"
        | RecordField.Arguments -> "arguments"
        | RecordField.Diff -> "diff"
        | RecordField.Part index -> "part:" + string<int> index.value


module RecordField =
    let internal part index =
        RecordField.Part(PartIndex.create index)
