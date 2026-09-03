namespace Galatea.Core

open System
open System.Text

[<RequireQualifiedAccess>]
type IdentityError =
    | MissingMaterial
    | InvalidMaterial
    | MaterialLimitExceeded
    | InvalidFormat

module Identity =
    let maximumMaterialParts = 8
    let maximumMaterialUtf8Bytes = 1024

module private StableIdentity =
    let private digestLength = 64

    let rec private validateMaterial remainingParts remainingBytes (material: string list) =
        match material with
        | [] -> Ok()
        | _ when remainingParts = 0 -> Error IdentityError.MaterialLimitExceeded
        | value :: tail ->
            if value.Length > remainingBytes then
                Error IdentityError.MaterialLimitExceeded
            else
                try
                    let byteLength = Utf8.byteCount value

                    if byteLength > remainingBytes then
                        Error IdentityError.MaterialLimitExceeded
                    else
                        validateMaterial (remainingParts - 1) (remainingBytes - byteLength) tail
                with :? EncoderFallbackException ->
                    Error IdentityError.InvalidMaterial

    let derive (kind: string) (material: string list) =
        match material with
        | [] -> Error IdentityError.MissingMaterial
        | _ ->
            match validateMaterial Identity.maximumMaterialParts Identity.maximumMaterialUtf8Bytes material with
            | Error error -> Error error
            | Ok() ->
                let digest =
                    Canonical.fields (kind :: material) |> Utf8.encode |> ContentAddress.digestBytes

                Ok(kind + "_" + digest)

    let tryParse kind (value: string | null) =
        let prefix = kind + "_"

        match value with
        | null -> Error IdentityError.InvalidFormat
        | value ->
            if
                value.Length <> prefix.Length + digestLength
                || not (value.StartsWith(prefix, StringComparison.Ordinal))
                || not (ContentAddress.isDigestText (value.Substring prefix.Length))
            then
                Error IdentityError.InvalidFormat
            else
                Ok value

[<Struct>]
type AgentId = private AgentId of string

module AgentId =
    let derive (material: string list) =
        StableIdentity.derive "agent" material |> Result.map AgentId

    let tryParse (value: string | null) =
        StableIdentity.tryParse "agent" value |> Result.map AgentId

    let toText (AgentId value) = value

[<Struct>]
type ThreadId = private ThreadId of string

module ThreadId =
    let derive (material: string list) =
        StableIdentity.derive "thread" material |> Result.map ThreadId

    let tryParse (value: string | null) =
        StableIdentity.tryParse "thread" value |> Result.map ThreadId

    let toText (ThreadId value) = value

[<Struct>]
type EventId = private EventId of string

module EventId =
    let derive (material: string list) =
        StableIdentity.derive "event" material |> Result.map EventId

    let tryParse (value: string | null) =
        StableIdentity.tryParse "event" value |> Result.map EventId

    let toText (EventId value) = value

[<Struct>]
type OperationId = private OperationId of string

module OperationId =
    let derive (material: string list) =
        StableIdentity.derive "operation" material |> Result.map OperationId

    let tryParse (value: string | null) =
        StableIdentity.tryParse "operation" value |> Result.map OperationId

    let toText (OperationId value) = value

[<Struct>]
type AttemptId = private AttemptId of string

module AttemptId =
    let derive operationId number =
        if number < 1L then
            Error IdentityError.InvalidMaterial
        else
            StableIdentity.derive
                "attempt"
                [ OperationId.toText operationId
                  number.ToString(Globalization.CultureInfo.InvariantCulture) ]
            |> Result.map AttemptId

    let tryParse (value: string | null) =
        StableIdentity.tryParse "attempt" value |> Result.map AttemptId

    let toText (AttemptId value) = value

[<RequireQualifiedAccess>]
type HistoryRecord =
    | Event of EventId
    | Operation of OperationId
    | Attempt of AttemptId

[<Struct>]
type HistoryId = private HistoryId of HistoryRecord

module HistoryId =
    [<Literal>]
    let private eventPrefix = "history_event_"

    [<Literal>]
    let private operationPrefix = "history_operation_"

    [<Literal>]
    let private attemptPrefix = "history_attempt_"

    let ofEvent id = HistoryId(HistoryRecord.Event id)
    let ofOperation id = HistoryId(HistoryRecord.Operation id)
    let ofAttempt id = HistoryId(HistoryRecord.Attempt id)
    let record (HistoryId value) = value

    let private digest (value: string) = value.Substring(value.IndexOf('_') + 1)

    let toText (HistoryId value) =
        match value with
        | HistoryRecord.Event id -> eventPrefix + digest (EventId.toText id)
        | HistoryRecord.Operation id -> operationPrefix + digest (OperationId.toText id)
        | HistoryRecord.Attempt id -> attemptPrefix + digest (AttemptId.toText id)

    let private parse (prefix: string) (identityPrefix: string) parser wrap (value: string) =
        if
            value.Length <> prefix.Length + 64
            || not (value.StartsWith(prefix, StringComparison.Ordinal))
        then
            Error IdentityError.InvalidFormat
        else
            parser (identityPrefix + value.Substring(prefix.Length)) |> Result.map wrap

    let tryParse (value: string | null) =
        match value with
        | null -> Error IdentityError.InvalidFormat
        | value when value.StartsWith(eventPrefix, StringComparison.Ordinal) ->
            parse eventPrefix "event_" EventId.tryParse ofEvent value
        | value when value.StartsWith(operationPrefix, StringComparison.Ordinal) ->
            parse operationPrefix "operation_" OperationId.tryParse ofOperation value
        | value -> parse attemptPrefix "attempt_" AttemptId.tryParse ofAttempt value

[<Struct>]
type GoalId = private GoalId of string

module GoalId =
    let derive (material: string list) =
        StableIdentity.derive "goal" material |> Result.map GoalId

    let tryParse (value: string | null) =
        StableIdentity.tryParse "goal" value |> Result.map GoalId

    let toText (GoalId value) = value

[<Struct>]
type MemoryItemId = private MemoryItemId of string

module MemoryItemId =
    let derive (material: string list) =
        StableIdentity.derive "memory" material |> Result.map MemoryItemId

    let tryParse (value: string | null) =
        StableIdentity.tryParse "memory" value |> Result.map MemoryItemId

    let toText (MemoryItemId value) = value

[<RequireQualifiedAccess>]
type ReminderKeyError = | InvalidFormat

[<Struct>]
type ReminderKey = private ReminderKey of string

module ReminderKey =
    let private validCharacter character =
        character >= 'a' && character <= 'z'
        || character >= '0' && character <= '9'
        || character = '-'
        || character = '_'
        || character = '.'

    let tryCreate (value: string | null) =
        match value with
        | null -> Error ReminderKeyError.InvalidFormat
        | value ->
            if
                value.Length < 1
                || value.Length > 64
                || not (Char.IsAsciiLetterOrDigit value[0])
                || not (Char.IsAsciiLetterOrDigit value[value.Length - 1])
                || value |> Seq.exists (validCharacter >> not)
            then
                Error ReminderKeyError.InvalidFormat
            else
                Ok(ReminderKey value)

    let value (ReminderKey value) = value

[<Struct>]
type ReminderId = private ReminderId of string

module ReminderId =
    let derive (material: string list) =
        StableIdentity.derive "reminder" material |> Result.map ReminderId

    let tryParse (value: string | null) =
        StableIdentity.tryParse "reminder" value |> Result.map ReminderId

    let toText (ReminderId value) = value
