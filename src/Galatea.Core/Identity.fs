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
        | value :: _ when isNull value -> Error IdentityError.InvalidMaterial
        | value :: tail when value.Length > remainingBytes -> Error IdentityError.MaterialLimitExceeded
        | value :: tail ->
            try
                let byteLength = Utf8.byteCount value

                if byteLength > remainingBytes then
                    Error IdentityError.MaterialLimitExceeded
                else
                    validateMaterial (remainingParts - 1) (remainingBytes - byteLength) tail
            with :? EncoderFallbackException ->
                Error IdentityError.InvalidMaterial

    let derive kind material =
        match material with
        | [] -> Error IdentityError.MissingMaterial
        | _ ->
            match validateMaterial Identity.maximumMaterialParts Identity.maximumMaterialUtf8Bytes material with
            | Error error -> Error error
            | Ok() ->
                let digest =
                    Canonical.fields (kind :: material) |> Utf8.encode |> ContentAddress.digestBytes

                Ok(kind + "_" + digest)

    let tryParse kind (value: string) =
        let prefix = kind + "_"

        if
            isNull value
            || value.Length <> prefix.Length + digestLength
            || not (value.StartsWith(prefix, StringComparison.Ordinal))
            || not (ContentAddress.isDigestText (value.Substring prefix.Length))
        then
            Error IdentityError.InvalidFormat
        else
            Ok value

[<Struct>]
type AgentId = private AgentId of string

module AgentId =
    let derive material =
        StableIdentity.derive "agent" material |> Result.map AgentId

    let tryParse value =
        StableIdentity.tryParse "agent" value |> Result.map AgentId

    let toText (AgentId value) = value

[<Struct>]
type ThreadId = private ThreadId of string

module ThreadId =
    let derive material =
        StableIdentity.derive "thread" material |> Result.map ThreadId

    let tryParse value =
        StableIdentity.tryParse "thread" value |> Result.map ThreadId

    let toText (ThreadId value) = value

[<Struct>]
type EventId = private EventId of string

module EventId =
    let derive material =
        StableIdentity.derive "event" material |> Result.map EventId

    let tryParse value =
        StableIdentity.tryParse "event" value |> Result.map EventId

    let toText (EventId value) = value

[<Struct>]
type HistoryId = private HistoryId of string

module HistoryId =
    let derive material =
        StableIdentity.derive "history" material |> Result.map HistoryId

    let tryParse value =
        StableIdentity.tryParse "history" value |> Result.map HistoryId

    let toText (HistoryId value) = value

[<Struct>]
type GoalId = private GoalId of string

module GoalId =
    let derive material =
        StableIdentity.derive "goal" material |> Result.map GoalId

    let tryParse value =
        StableIdentity.tryParse "goal" value |> Result.map GoalId

    let toText (GoalId value) = value

[<Struct>]
type MemoryItemId = private MemoryItemId of string

module MemoryItemId =
    let derive material =
        StableIdentity.derive "memory" material |> Result.map MemoryItemId

    let tryParse value =
        StableIdentity.tryParse "memory" value |> Result.map MemoryItemId

    let toText (MemoryItemId value) = value

[<Struct>]
type ActionId = private ActionId of string

module ActionId =
    let derive material =
        StableIdentity.derive "action" material |> Result.map ActionId

    let tryParse value =
        StableIdentity.tryParse "action" value |> Result.map ActionId

    let toText (ActionId value) = value

[<Struct>]
type ReminderId = private ReminderId of string

module ReminderId =
    let derive material =
        StableIdentity.derive "reminder" material |> Result.map ReminderId

    let tryParse value =
        StableIdentity.tryParse "reminder" value |> Result.map ReminderId

    let toText (ReminderId value) = value

[<Struct>]
type ReminderOccurrenceId = private ReminderOccurrenceId of string

module ReminderOccurrenceId =
    let derive reminder sequence =
        if sequence <= 0L then
            Error IdentityError.InvalidMaterial
        else
            StableIdentity.derive
                "occurrence"
                [ ReminderId.toText reminder
                  sequence.ToString(Globalization.CultureInfo.InvariantCulture) ]
            |> Result.map ReminderOccurrenceId

    let tryParse value =
        StableIdentity.tryParse "occurrence" value |> Result.map ReminderOccurrenceId

    let toText (ReminderOccurrenceId value) = value
