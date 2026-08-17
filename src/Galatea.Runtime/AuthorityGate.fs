namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type AuthorityFailure =
    | InvalidAuthority
    | MissingRestriction
    | Revoked
    | RevisionExhausted
    | Dispatcher of DispatcherFailure
    | Operation of OperationError
    | ModelAttempt of ModelAttemptError
    | CorruptStore of message: string
    | StorageFailure of message: string

type AuthorityError =
    { authorityBinding: string
      reason: AuthorityFailure }

module AuthorityGate =

    let private error authority reason =
        Error
            { authorityBinding = authority
              reason = reason }

    let private validateAuthority authority =
        if String.IsNullOrWhiteSpace authority then
            Error AuthorityFailure.InvalidAuthority
        else
            match ExactText.tryCreate 256L authority with
            | Ok _ -> Ok authority
            | Error _ -> Error AuthorityFailure.InvalidAuthority

    let private decisionText =
        function
        | RestrictionDecision.Allowed -> "allowed"
        | RestrictionDecision.Revoked -> "revoked"

    let private parseDecision =
        function
        | "allowed" -> RestrictionDecision.Allowed
        | "revoked" -> RestrictionDecision.Revoked
        | _ -> invalidOp "stored authority restriction decision is invalid"

    let private protect authority work =
        try
            work ()
        with
        | :? InvalidOperationException as failure -> error authority (AuthorityFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error authority (AuthorityFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error authority (AuthorityFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error authority (AuthorityFailure.StorageFailure failure.Message)

    let setRestriction agent authority decision policyDigest changedAt =
        match validateAuthority authority with
        | Error failure -> error authority failure
        | Ok validAuthority ->
            protect validAuthority (fun () ->
                use connection =
                    Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

                use transaction = connection.BeginTransaction(false)
                use current = connection.CreateCommand()
                current.Transaction <- transaction

                current.CommandText <-
                    "SELECT revision FROM authority_restrictions WHERE authority_binding = @authority_binding;"

                Rows.parameter current "@authority_binding" validAuthority
                let stored = current.ExecuteScalar()

                let revision =
                    if isNull stored || Convert.IsDBNull stored then
                        1L
                    else
                        let value = Convert.ToInt64 stored

                        if value = Int64.MaxValue then 0L else value + 1L

                if revision = 0L then
                    error validAuthority AuthorityFailure.RevisionExhausted
                else
                    let (Instant changedAtValue) = changedAt

                    Rows.execute
                        connection
                        transaction
                        "INSERT INTO authority_restrictions(authority_binding, revision, decision, policy_digest, changed_at) VALUES (@authority_binding, @revision, @decision, @policy_digest, @changed_at) ON CONFLICT(authority_binding) DO UPDATE SET revision = excluded.revision, decision = excluded.decision, policy_digest = excluded.policy_digest, changed_at = excluded.changed_at;"
                        [ "@authority_binding", box validAuthority
                          "@revision", box revision
                          "@decision", box (decisionText decision)
                          "@policy_digest", box (ContentDigest.toText policyDigest)
                          "@changed_at", box changedAtValue ]
                    |> ignore

                    transaction.Commit()

                    Ok(RestrictionSnapshot.create validAuthority revision decision policyDigest changedAt))

    let private readRestriction (connection: SqliteConnection) (transaction: SqliteTransaction) authority =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT revision, decision, policy_digest, changed_at FROM authority_restrictions WHERE authority_binding = @authority_binding;"

        Rows.parameter command "@authority_binding" authority
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let revision = reader.GetInt64(0)
            let decision = parseDecision (reader.GetString(1))

            let digest =
                ContentDigest.tryParse (reader.GetString(2))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored restriction digest: %A" failure))

            let changedAt = Instant(reader.GetInt64(3))

            if reader.Read() then
                invalidOp "an authority binding has duplicate restriction rows"

            Some(RestrictionSnapshot.create authority revision decision digest changedAt)

    let authorizeAction limits dispatcher actionId spec =
        let authority = ActionBinding.authority spec.binding

        match Dispatcher.beginAuthorization dispatcher with
        | Error failure -> error authority (AuthorityFailure.Dispatcher failure.reason)
        | Ok operationLease ->
            use _operationLease = operationLease
            let agent = Dispatcher.agent dispatcher

            protect authority (fun () ->
                use connection =
                    Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

                use transaction = connection.BeginTransaction(false)

                if not (Dispatcher.isCurrentInTransaction connection transaction dispatcher) then
                    error authority (AuthorityFailure.Dispatcher DispatcherFailure.NotActive)
                else
                    match readRestriction connection transaction authority with
                    | None -> error authority AuthorityFailure.MissingRestriction
                    | Some restriction when RestrictionSnapshot.decision restriction = RestrictionDecision.Revoked ->
                        error authority AuthorityFailure.Revoked
                    | Some restriction ->
                        let authorization =
                            DispatchAuthorization.create
                                (Agent.id agent)
                                (Dispatcher.owner dispatcher)
                                (Dispatcher.generation dispatcher)
                                authority
                                (RestrictionSnapshot.revision restriction)
                                (RestrictionSnapshot.policyDigest restriction)

                        match
                            Operations.authorizeInitialInTransaction
                                limits
                                agent
                                connection
                                transaction
                                actionId
                                spec
                                authorization
                        with
                        | Error failure -> error authority (AuthorityFailure.Operation failure)
                        | Ok attempt ->
                            transaction.Commit()
                            Ok attempt)

    let authorizeModel dispatcher call binding authorizedAt =
        let authority = ModelBinding.account binding

        match Dispatcher.beginAuthorization dispatcher with
        | Error failure -> error authority (AuthorityFailure.Dispatcher failure.reason)
        | Ok operationLease ->
            use _operationLease = operationLease
            let agent = Dispatcher.agent dispatcher

            protect authority (fun () ->
                use connection =
                    Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

                use transaction = connection.BeginTransaction(false)

                if
                    (call |> ModelCall.agent |> Agent.id) <> (agent |> Agent.id)
                    || not (Dispatcher.isCurrentInTransaction connection transaction dispatcher)
                then
                    error authority (AuthorityFailure.Dispatcher DispatcherFailure.NotActive)
                else
                    match readRestriction connection transaction authority with
                    | None -> error authority AuthorityFailure.MissingRestriction
                    | Some restriction when RestrictionSnapshot.decision restriction = RestrictionDecision.Revoked ->
                        error authority AuthorityFailure.Revoked
                    | Some restriction ->
                        let authorization =
                            DispatchAuthorization.create
                                (Agent.id agent)
                                (Dispatcher.owner dispatcher)
                                (Dispatcher.generation dispatcher)
                                authority
                                (RestrictionSnapshot.revision restriction)
                                (RestrictionSnapshot.policyDigest restriction)

                        match
                            ModelAttempt.authorizeInTransaction
                                connection
                                transaction
                                binding
                                authorization
                                authorizedAt
                                call
                        with
                        | Error failure -> error authority (AuthorityFailure.ModelAttempt failure)
                        | Ok attempt ->
                            transaction.Commit()
                            Ok attempt)

    let authorizeRecovery limits dispatcher actionId spec =
        let authority = ActionBinding.authority spec.binding

        match Dispatcher.beginAuthorization dispatcher with
        | Error failure -> error authority (AuthorityFailure.Dispatcher failure.reason)
        | Ok operationLease ->
            use _operationLease = operationLease
            let agent = Dispatcher.agent dispatcher

            protect authority (fun () ->
                use connection =
                    Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

                use transaction = connection.BeginTransaction(false)

                if not (Dispatcher.isCurrentInTransaction connection transaction dispatcher) then
                    error authority (AuthorityFailure.Dispatcher DispatcherFailure.NotActive)
                else
                    match readRestriction connection transaction authority with
                    | None -> error authority AuthorityFailure.MissingRestriction
                    | Some restriction when RestrictionSnapshot.decision restriction = RestrictionDecision.Revoked ->
                        error authority AuthorityFailure.Revoked
                    | Some restriction ->
                        let authorization =
                            DispatchAuthorization.create
                                (Agent.id agent)
                                (Dispatcher.owner dispatcher)
                                (Dispatcher.generation dispatcher)
                                authority
                                (RestrictionSnapshot.revision restriction)
                                (RestrictionSnapshot.policyDigest restriction)

                        match
                            Operations.authorizeRecoveryInTransaction
                                limits
                                agent
                                connection
                                transaction
                                actionId
                                spec
                                authorization
                        with
                        | Error failure -> error authority (AuthorityFailure.Operation failure)
                        | Ok attempt ->
                            transaction.Commit()
                            Ok attempt)
