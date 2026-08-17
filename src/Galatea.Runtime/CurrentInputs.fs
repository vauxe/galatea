namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type CurrentInputFailure =
    | Duplicate
    | RevisionExhausted
    | Dispatcher of DispatcherFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type CurrentInputError =
    { target: ContextCurrentRef option
      reason: CurrentInputFailure }

type CurrentInputSnapshot =
    private
        { capabilitiesValue: ContextCapabilities
          requiredItemsValue: RequiredContextItem list }

module CurrentInputSnapshot =
    let capabilities snapshot = snapshot.capabilitiesValue
    let requiredItems snapshot = snapshot.requiredItemsValue

exception private CurrentInputAbort of CurrentInputError

module CurrentInputs =

    let private error target reason =
        Error { target = target; reason = reason }

    let private abort target reason =
        raise (
            CurrentInputAbort
                { target = Some target
                  reason = reason }
        )

    let internal capabilitiesDigest values = values |> Codec.encode |> Codec.digest

    let internal requiredItemDigest item =
        item |> RequiredContextItem.content |> Codec.encode |> Codec.digest

    let private read (connection: SqliteConnection) (transaction: SqliteTransaction) target =
        let kind, identity = State.currentInputKey target
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT revision, value_digest FROM current_inputs WHERE target_kind = @kind AND target_identity = @identity;"

        Rows.parameter command "@kind" kind
        Rows.parameter command "@identity" identity
        use reader = command.ExecuteReader()

        let value =
            if reader.Read() then
                let revision = reader.GetInt64(0)
                let digest = reader.GetString(1)

                if reader.Read() then
                    invalidOp "a current input has duplicate rows"

                Some(revision, digest)
            else
                None

        value

    let private insert connection transaction target revision digest =
        let kind, identity = State.currentInputKey target

        Rows.execute
            connection
            transaction
            "INSERT INTO current_inputs(target_kind, target_identity, revision, value_digest) VALUES (@kind, @identity, @revision, @digest);"
            [ "@kind", box kind
              "@identity", box identity
              "@revision", box revision
              "@digest", box digest ]
        |> fun changed ->
            if changed <> 1 then
                invalidOp "a current input could not be inserted"

    let internal persistExact connection transaction target revision digest =
        match read connection transaction target with
        | Some(storedRevision, storedDigest) ->
            storedRevision = Revision.toInt64 revision
            && String.Equals(storedDigest, digest, StringComparison.Ordinal)
        | None ->
            insert connection transaction target (Revision.toInt64 revision) digest
            true

    let internal matches connection transaction target revision digest =
        match read connection transaction target with
        | Some(storedRevision, storedDigest) ->
            storedRevision = Revision.toInt64 revision
            && String.Equals(storedDigest, digest, StringComparison.Ordinal)
        | None -> false

    let internal removeOpenOperationInTransaction connection transaction actionId =
        let target = ContextCurrentRef.Required(RequiredContextRef.OpenOperation actionId)

        let kind, identity = State.currentInputKey target

        let removed =
            Rows.execute
                connection
                transaction
                "DELETE FROM current_inputs WHERE target_kind = @kind AND target_identity = @identity;"
                [ "@kind", box kind; "@identity", box identity ]

        if removed > 1 then
            invalidOp "an open-operation current input has duplicate rows"

    let private publish connection transaction target digest =
        match read connection transaction target with
        | None ->
            insert connection transaction target (Revision.toInt64 Revision.initial) digest
            Revision.initial
        | Some(storedRevision, storedDigest) when String.Equals(storedDigest, digest, StringComparison.Ordinal) ->
            Revision.tryCreate storedRevision
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "stored current-input revision is invalid: %A" failure))
        | Some(Int64.MaxValue, _) -> abort target CurrentInputFailure.RevisionExhausted
        | Some(storedRevision, _) ->
            let next = storedRevision + 1L
            let kind, identity = State.currentInputKey target

            let changed =
                Rows.execute
                    connection
                    transaction
                    "UPDATE current_inputs SET revision = @next, value_digest = @digest WHERE target_kind = @kind AND target_identity = @identity AND revision = @stored_revision;"
                    [ "@next", box next
                      "@digest", box digest
                      "@kind", box kind
                      "@identity", box identity
                      "@stored_revision", box storedRevision ]

            if changed <> 1 then
                invalidOp "a current input could not advance"

            Revision.tryCreate next
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "advanced current-input revision is invalid: %A" failure))

    let private removeObsoleteRequiredInputs (connection: SqliteConnection) (transaction: SqliteTransaction) targets =
        let retained =
            targets
            |> List.choose (fun target ->
                match target with
                | ContextCurrentRef.Required(RequiredContextRef.Capability _)
                | ContextCurrentRef.Required(RequiredContextRef.Limit _) -> Some(State.currentInputKey target)
                | _ -> None)
            |> Set.ofList

        use read = connection.CreateCommand()
        read.Transaction <- transaction

        read.CommandText <-
            "SELECT target_kind, target_identity FROM current_inputs WHERE target_kind IN ('required_capability', 'required_limit');"

        use reader = read.ExecuteReader()
        let obsolete = ResizeArray<string * string>()

        while reader.Read() do
            let key = reader.GetString(0), reader.GetString(1)

            if not (Set.contains key retained) then
                obsolete.Add key

        reader.Close()

        for kind, identity in obsolete do
            let removed =
                Rows.execute
                    connection
                    transaction
                    "DELETE FROM current_inputs WHERE target_kind = @kind AND target_identity = @identity;"
                    [ "@kind", box kind; "@identity", box identity ]

            if removed <> 1 then
                invalidOp "an obsolete current input could not be removed"

    let synchronize dispatcher thread values requiredItems =
        match Dispatcher.beginAuthorization dispatcher with
        | Error failure -> error None (CurrentInputFailure.Dispatcher failure.reason)
        | Ok operationLease ->
            use _operationLease = operationLease
            let agent = Dispatcher.agent dispatcher

            try
                let targets =
                    requiredItems
                    |> List.map (RequiredContextItem.reference >> ContextCurrentRef.Required)

                if List.length targets <> (targets |> List.distinct |> List.length) then
                    error None CurrentInputFailure.Duplicate
                else
                    use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                    use transaction = connection.BeginTransaction(false)

                    if not (Dispatcher.isCurrentInTransaction connection transaction dispatcher) then
                        error None (CurrentInputFailure.Dispatcher DispatcherFailure.NotActive)
                    else
                        let capabilityTarget = ContextCurrentRef.Capabilities thread

                        removeObsoleteRequiredInputs connection transaction targets

                        let capabilityRevision =
                            publish connection transaction capabilityTarget (capabilitiesDigest values)

                        let required =
                            requiredItems
                            |> List.map (fun item ->
                                let target = ContextCurrentRef.Required(RequiredContextItem.reference item)
                                let revision = publish connection transaction target (requiredItemDigest item)

                                RequiredContextItem.create
                                    (RequiredContextItem.reference item)
                                    revision
                                    (RequiredContextItem.content item))

                        transaction.Commit()

                        Ok
                            { capabilitiesValue = ContextCapabilities.create capabilityRevision values
                              requiredItemsValue = required }
            with
            | CurrentInputAbort failure -> Error failure
            | :? InvalidOperationException as failure -> error None (CurrentInputFailure.CorruptStore failure.Message)
            | :? SqliteException as failure -> error None (CurrentInputFailure.StorageFailure failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error None (CurrentInputFailure.StorageFailure failure.Message)
            | :? IOException as failure -> error None (CurrentInputFailure.StorageFailure failure.Message)
