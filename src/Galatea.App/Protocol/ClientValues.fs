namespace Galatea.Protocol

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Text.Json
open System.Text.Json.Serialization
open Microsoft.FSharp.Reflection

module ClientLimits =
    /// Maximum UTF-8 bytes in one message's inline text, including context-only messages.
    let maxMessageUtf8Bytes = 65_536L

    let maxObjectUtf8Bytes = 1_048_576

    /// History reply budget, leaving room within `maxObjectUtf8Bytes` for the notification envelope.
    let maxReplyUtf8Bytes = 900_000

    /// Maximum UTF-8 bytes in one approval or user question prompt.
    let maxQuestionUtf8Bytes = 32_768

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

module internal WireCases =
    let private cache = ConcurrentDictionary<Type, Dictionary<string, obj>>()

    let tryFind<'T when 'T :> IWireValue<'T> and 'T: not null> (text: string) : 'T option =
        let table =
            cache.GetOrAdd(
                typeof<'T>,
                Func<Type, Dictionary<string, obj>>(fun target ->
                    let map = Dictionary<string, obj>(StringComparer.Ordinal)

                    for case in FSharpType.GetUnionCases target do
                        if case.GetFields().Length = 0 then
                            let raw = FSharpValue.MakeUnion(case, [||]) |> nonNull
                            map[(raw :?> 'T).key] <- raw

                    map)
            )

        match table.TryGetValue text with
        | true, value -> Some(value :?> 'T)
        | false, _ -> None

    let tryParse<'T when 'T :> IWireValue<'T> and 'T: not null> (error: string) (text: string) : Result<'T, string> =
        match tryFind<'T> text with
        | Some value -> Ok value
        | None -> Error error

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
type ContentPartKind =
    | Text
    | Media
    | Reference

    member this.key =
        match this with
        | ContentPartKind.Media -> "media"
        | ContentPartKind.Reference -> "reference"
        | ContentPartKind.Text -> "text"

    interface IWireValue<ContentPartKind> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<ContentPartKind> "is not a known content part kind." value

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

    interface IWireValue<SessionRunState> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<SessionRunState> "is not a known Session state." value

/// How a Session's tool calls are permitted: the same modes as the agent core and `permissions.mode`.
[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type SessionPermissionMode =
    | Default
    | AcceptEdits
    | Plan
    | Auto
    | Bypass

    member this.key =
        match this with
        | SessionPermissionMode.Default -> "default"
        | SessionPermissionMode.AcceptEdits -> "acceptEdits"
        | SessionPermissionMode.Plan -> "plan"
        | SessionPermissionMode.Auto -> "auto"
        | SessionPermissionMode.Bypass -> "bypass"

    interface IWireValue<SessionPermissionMode> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<SessionPermissionMode> "is not a known permission mode." value

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type RecordField =
    | Text
    | Arguments
    | Part of index: int

    member this.key =
        match this with
        | RecordField.Text -> "text"
        | RecordField.Arguments -> "arguments"
        | RecordField.Part index when index >= 0 -> "part:" + string<int> index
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

    static member tryParse value =
        WireCases.tryParse<ProviderKind> "Unknown model dialect." value

    interface IWireValue<ProviderKind> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<ProviderKind> "is not a known model dialect." value

/// Tool names remain open; the category is closed.
[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type CapabilityKind =
    | Tool
    | Skill
    | Mcp

    member this.key =
        match this with
        | CapabilityKind.Tool -> "tool"
        | CapabilityKind.Skill -> "skill"
        | CapabilityKind.Mcp -> "mcp"

    interface IWireValue<CapabilityKind> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<CapabilityKind> "is not a known capability kind." value

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ActivationState =
    | Activated
    | Notice
    | Unavailable

    member this.key =
        match this with
        | ActivationState.Activated -> "activated"
        | ActivationState.Notice -> "notice"
        | ActivationState.Unavailable -> "unavailable"

    interface IWireValue<ActivationState> with
        member this.key = this.key

        static member parse value =
            WireCases.tryParse<ActivationState> "is not a known activation state." value
