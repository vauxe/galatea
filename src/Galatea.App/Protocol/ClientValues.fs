namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module ClientLimits =
    /// Maximum UTF-8 bytes in one message's inline text, including context-only messages.
    let maxMessageUtf8Bytes = 65_536L

    let maxFocusUtf8Bytes = 4_096

    let maxInstructionsUtf8Bytes = 65_536

    let maxObjectUtf8Bytes = 1_048_576

    /// History reply budget, leaving room within `maxObjectUtf8Bytes` for the notification envelope.
    let maxReplyUtf8Bytes = 900_000

    let requestPreviewPageSize = 64

    /// Maximum UTF-8 bytes in one approval or user question prompt.
    let maxQuestionUtf8Bytes = 32_768

/// Serialization of host-to-client messages.
/// An absent value (`None`) is an omitted member, never `null`; a member the host always writes keeps its value.
module HostJson =
    let tag = "kind"

    let caseName (name: string) =
        JsonNamingPolicy.SnakeCaseLower.ConvertName name

    let private options =
        let value = JsonSerializerOptions(JsonSerializerOptions.Strict)
        value.RespectRequiredConstructorParameters <- false
        value.Converters.Add(WireValueConverter())

        JsonFSharpOptions
            .Default()
            .WithTypes(JsonFSharpTypes.Unions ||| JsonFSharpTypes.Options)
            .WithUnionInternalTag()
            .WithUnionNamedFields()
            .WithUnionTagName(tag)
            .WithUnionTagNamingPolicy(JsonNamingPolicy.SnakeCaseLower)
            .WithUnionAllowUnorderedTag()
            .WithSkippableOptionFields(SkippableOptionFields.Always)
            .AddToJsonSerializerOptions(value)

        value.DefaultIgnoreCondition <- JsonIgnoreCondition.WhenWritingNull
        value.MakeReadOnly true
        value

    let private decoder = StrictJson.Decoder(options, (tag, caseName))

    let decode<'T> (root: JsonElement) = decoder.Decode<'T> root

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

        static member parse value =
            RecordId.tryCreate value |> Result.mapError (fun _ -> "must not be empty.")

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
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

    static member internal tryOfKey value =
        match value with
        | "idle" -> Some SessionRunState.Idle
        | "running" -> Some SessionRunState.Running
        | "waiting" -> Some SessionRunState.Waiting
        | "closed" -> Some SessionRunState.Closed
        | _ -> None

    interface IWireValue<SessionRunState> with
        member this.key = this.key

        static member parse value =
            SessionRunState.tryOfKey value |> ofOption "is not a known Session state."

/// How a Session's tool calls are permitted: the same modes as the agent core and `permissions.mode`.
[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type SessionPermissionMode =
    | Auto
    | Ask
    | Plan
    | Bypass

    member this.key =
        match this with
        | SessionPermissionMode.Ask -> "ask"
        | SessionPermissionMode.Plan -> "plan"
        | SessionPermissionMode.Auto -> "auto"
        | SessionPermissionMode.Bypass -> "bypass"

    static member tryOfKey value =
        match value with
        | "ask" -> Some SessionPermissionMode.Ask
        | "plan" -> Some SessionPermissionMode.Plan
        | "auto" -> Some SessionPermissionMode.Auto
        | "bypass" -> Some SessionPermissionMode.Bypass
        | _ -> None

    interface IWireValue<SessionPermissionMode> with
        member this.key = this.key

        static member parse value =
            SessionPermissionMode.tryOfKey value
            |> ofOption "is not a known permission mode."

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type RecordField =
    | Text
    | Reasoning
    | Arguments
    | Diff
    | Part of index: int

    member this.key =
        match this with
        | RecordField.Text -> "text"
        | RecordField.Reasoning -> "reasoning"
        | RecordField.Arguments -> "arguments"
        | RecordField.Diff -> "diff"
        | RecordField.Part index when index >= 0 -> "part:" + string<int> index
        | RecordField.Part _ -> invalidOp "Part index is invalid."

    static member tryOfKey(value: string) =
        match value with
        | "text" -> Ok RecordField.Text
        | "reasoning" -> Ok RecordField.Reasoning
        | "arguments" -> Ok RecordField.Arguments
        | "diff" -> Ok RecordField.Diff
        | value when value.StartsWith("part:", StringComparison.Ordinal) ->
            match Int32.TryParse(value.Substring(5)) with
            | true, index when index >= 0 -> Ok(RecordField.Part index)
            | _ -> Error "Part index is invalid."
        | _ -> Error "Unknown record text field."

    interface IWireValue<RecordField> with
        member this.key = this.key
        static member parse value = RecordField.tryOfKey value
