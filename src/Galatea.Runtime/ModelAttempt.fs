namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type ModelBindingField =
    | Provider
    | Account
    | Model
    | Transport
    | CredentialBinding

[<RequireQualifiedAccess>]
type ModelBindingError =
    | Missing of ModelBindingField
    | InvalidText of ModelBindingField
    | TooLarge of ModelBindingField

type ModelBinding =
    private
        { providerValue: string
          accountValue: string
          modelValue: string
          transportValue: string
          credentialBindingValue: string }

module ModelBinding =

    let private validate field value =
        if String.IsNullOrWhiteSpace value then
            Error(ModelBindingError.Missing field)
        else
            match ExactText.tryCreate 256L value with
            | Ok _ -> Ok value
            | Error ContentError.InvalidText -> Error(ModelBindingError.InvalidText field)
            | Error _ -> Error(ModelBindingError.TooLarge field)

    let tryCreate provider account model transport credentialBinding =
        match
            validate ModelBindingField.Provider provider,
            validate ModelBindingField.Account account,
            validate ModelBindingField.Model model,
            validate ModelBindingField.Transport transport,
            validate ModelBindingField.CredentialBinding credentialBinding
        with
        | Ok provider, Ok account, Ok model, Ok transport, Ok credential ->
            Ok
                { providerValue = provider
                  accountValue = account
                  modelValue = model
                  transportValue = transport
                  credentialBindingValue = credential }
        | Error failure, _, _, _, _
        | _, Error failure, _, _, _
        | _, _, Error failure, _, _
        | _, _, _, Error failure, _
        | _, _, _, _, Error failure -> Error failure

    let provider binding = binding.providerValue
    let account binding = binding.accountValue
    let model binding = binding.modelValue
    let transport binding = binding.transportValue
    let credentialBinding binding = binding.credentialBindingValue

[<RequireQualifiedAccess>]
type ModelAttemptStatus =
    | Authorized
    | Returned of byte[]
    | Failed of ExactText
    | Lost of ExactText

[<RequireQualifiedAccess>]
type ModelAttemptFailure =
    | MissingCall
    | CallNotRecorded
    | AlreadyExists
    | NotAuthorized
    | NotReturned
    | ResponseTooLarge
    | InvalidDiagnostic
    | CorruptStore of message: string
    | StorageFailure of message: string

type ModelAttemptError =
    { callId: ModelCallId
      reason: ModelAttemptFailure }

type ModelAttempt =
    private
        { callValue: ModelCall
          bindingValue: ModelBinding
          authorizationValue: DispatchAuthorization
          statusValue: ModelAttemptStatus }

module ModelAttempt =

    let binding attempt = attempt.bindingValue
    let authorization attempt = attempt.authorizationValue
    let status attempt = attempt.statusValue

    let private error callId reason =
        Error { callId = callId; reason = reason }

    let private settleResources connection transaction settlement completedAt callId =
        match
            ResourceLedger.settleModelInTransaction
                connection
                transaction
                (ModelCallId.toText callId)
                settlement
                completedAt
        with
        | Ok() -> ()
        | Error failure -> invalidOp (sprintf "model resource settlement failed: %A" failure.reason)

    let private protect callId work =
        try
            work ()
        with
        | :? InvalidOperationException as failure -> error callId (ModelAttemptFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error callId (ModelAttemptFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error callId (ModelAttemptFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error callId (ModelAttemptFailure.StorageFailure failure.Message)

    let private storedBinding provider account model transport credential =
        ModelBinding.tryCreate provider account model transport credential
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored model binding: %A" failure))

    let private storedDiagnostic byteLength value =
        let diagnostic =
            ExactText.tryCreate byteLength value
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored model diagnostic: %A" failure))

        if ExactText.utf8ByteLength diagnostic <> byteLength || byteLength <= 0L then
            invalidOp "stored model diagnostic length is inconsistent"

        diagnostic

    let private storedAuthorization call binding owner generation restrictionRevision restrictionDigest =
        let dispatcherOwner =
            DispatcherOwner.tryCreate owner
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "invalid stored model dispatcher owner: %A" failure))

        let digest =
            ContentDigest.tryParse restrictionDigest
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "invalid stored model restriction digest: %A" failure))

        DispatchAuthorization.create
            (call |> ModelCall.agent |> Agent.id)
            dispatcherOwner
            generation
            (ModelBinding.account binding)
            restrictionRevision
            digest

    let private load (reader: SqliteDataReader) call =
        let binding =
            storedBinding
                (reader.GetString(0))
                (reader.GetString(1))
                (reader.GetString(2))
                (reader.GetString(3))
                (reader.GetString(4))

        let authorization =
            storedAuthorization
                call
                binding
                (reader.GetString(5))
                (reader.GetInt64(6))
                (reader.GetInt64(7))
                (reader.GetString(8))

        let status =
            match reader.GetString(9) with
            | "authorized" -> ModelAttemptStatus.Authorized
            | "returned" ->
                let digest = reader.GetString(10)
                let byteLength = reader.GetInt64(11)

                if
                    byteLength < 0L
                    || byteLength > ModelCall.responseReserveUnits call
                    || byteLength > int64 Array.MaxLength
                then
                    invalidOp "stored model response exceeds its recorded capacity"

                let response = reader.GetFieldValue<byte[]>(12)

                if
                    response.LongLength <> byteLength
                    || not (String.Equals(Codec.digest response, digest, StringComparison.Ordinal))
                then
                    invalidOp "stored model response does not match its digest"

                ModelAttemptStatus.Returned response
            | "failed" ->
                storedDiagnostic (reader.GetInt64(14)) (reader.GetString(13))
                |> ModelAttemptStatus.Failed
            | "lost" ->
                storedDiagnostic (reader.GetInt64(14)) (reader.GetString(13))
                |> ModelAttemptStatus.Lost
            | _ -> invalidOp "stored model attempt status is invalid"

        { callValue = call
          bindingValue = binding
          authorizationValue = authorization
          statusValue = status }

    let openExisting call =
        let callId = ModelCall.id call

        protect callId (fun () ->
            use connection =
                Store.openConnection SqliteOpenMode.ReadOnly (call |> ModelCall.agent |> Agent.store)

            use transaction = connection.BeginTransaction(true)
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT provider, account, model, transport, credential_binding, dispatcher_owner, dispatcher_generation, restriction_revision, restriction_digest, status, response_digest, response_byte_length, response_payload, diagnostic, diagnostic_utf8_bytes FROM model_attempts WHERE call_id = @call_id;"

            Rows.parameter command "@call_id" (ModelCallId.toText callId)
            use reader = command.ExecuteReader()

            let result =
                if reader.Read() then
                    let attempt = load reader call

                    if reader.Read() then
                        invalidOp "a model call has duplicate attempts"

                    Some attempt
                else
                    None

            reader.Close()
            transaction.Commit()
            Ok result)

    let internal authorizeInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        binding
        authorization
        authorizedAt
        call
        =
        let callId = ModelCall.id call

        if
            DispatchAuthorization.agent authorization
            <> (call |> ModelCall.agent |> Agent.id)
            || not (
                String.Equals(
                    DispatchAuthorization.authority authorization,
                    ModelBinding.account binding,
                    StringComparison.Ordinal
                )
            )
        then
            error callId ModelAttemptFailure.NotAuthorized
        else
            use read = connection.CreateCommand()
            read.Transaction <- transaction
            read.CommandText <- "SELECT status FROM model_calls WHERE call_id = @call_id;"
            Rows.parameter read "@call_id" (ModelCallId.toText callId)
            let storedStatus = read.ExecuteScalar()

            if isNull storedStatus then
                error callId ModelAttemptFailure.MissingCall
            elif not (String.Equals(Convert.ToString storedStatus, "recorded", StringComparison.Ordinal)) then
                error callId ModelAttemptFailure.CallNotRecorded
            else
                let exists =
                    Rows.scalarInt64
                        connection
                        transaction
                        "SELECT EXISTS(SELECT 1 FROM model_attempts WHERE call_id = @call_id);"
                        [ "@call_id", box (ModelCallId.toText callId) ]

                if exists <> 0L then
                    error callId ModelAttemptFailure.AlreadyExists
                else
                    let (Instant authorizedAtValue) = authorizedAt

                    Rows.execute
                        connection
                        transaction
                        "INSERT INTO model_attempts(call_id, provider, account, model, transport, credential_binding, dispatcher_owner, dispatcher_generation, restriction_revision, restriction_digest, authorized_at, status, completed_at, response_digest, response_byte_length, response_payload, diagnostic, diagnostic_utf8_bytes) VALUES (@call_id, @provider, @account, @model, @transport, @credential, @dispatcher_owner, @dispatcher_generation, @restriction_revision, @restriction_digest, @authorized_at, 'authorized', NULL, NULL, NULL, NULL, NULL, NULL);"
                        [ "@call_id", box (ModelCallId.toText callId)
                          "@provider", box (ModelBinding.provider binding)
                          "@account", box (ModelBinding.account binding)
                          "@model", box (ModelBinding.model binding)
                          "@transport", box (ModelBinding.transport binding)
                          "@credential", box (ModelBinding.credentialBinding binding)
                          "@dispatcher_owner",
                          box (authorization |> DispatchAuthorization.dispatcherOwner |> DispatcherOwner.text)
                          "@dispatcher_generation", box (DispatchAuthorization.dispatcherGeneration authorization)
                          "@restriction_revision", box (DispatchAuthorization.restrictionRevision authorization)
                          "@restriction_digest",
                          box (authorization |> DispatchAuthorization.restrictionDigest |> ContentDigest.toText)
                          "@authorized_at", box authorizedAtValue ]
                    |> ignore

                    Ok
                        { callValue = call
                          bindingValue = binding
                          authorizationValue = authorization
                          statusValue = ModelAttemptStatus.Authorized }

    let recordReturned (maximumResponseBytes: int64) completedAt (response: byte[]) usage (attempt: ModelAttempt) =
        let call = attempt.callValue
        let callId = ModelCall.id call

        if
            isNull response
            || maximumResponseBytes < 0L
            || response.LongLength > maximumResponseBytes
            || response.LongLength > ModelCall.responseReserveUnits call
        then
            error callId ModelAttemptFailure.ResponseTooLarge
        else
            protect callId (fun () ->
                use connection =
                    Store.openConnection SqliteOpenMode.ReadWrite (call |> ModelCall.agent |> Agent.store)

                use transaction = connection.BeginTransaction(false)
                let (Instant completedAtValue) = completedAt

                let updated =
                    Rows.execute
                        connection
                        transaction
                        "UPDATE model_attempts SET status = 'returned', completed_at = @completed_at, response_digest = @digest, response_byte_length = @byte_length, response_payload = @payload WHERE call_id = @call_id AND status = 'authorized';"
                        [ "@completed_at", box completedAtValue
                          "@digest", box (Codec.digest response)
                          "@byte_length", box response.LongLength
                          "@payload", box response
                          "@call_id", box (ModelCallId.toText callId) ]

                if updated <> 1 then
                    error callId ModelAttemptFailure.NotAuthorized
                else
                    let settlement =
                        usage |> Option.map ResourceUsage.spendUnits |> ResourceSettlement.Observed

                    settleResources connection transaction settlement completedAt callId
                    transaction.Commit()

                    Ok
                        { attempt with
                            statusValue = ModelAttemptStatus.Returned response })

    let private recordTerminalWithoutResponse storedStatus rejection settlement completedAt diagnostic attempt =
        let call = attempt.callValue
        let callId = ModelCall.id call
        let diagnosticUnits = ExactText.utf8ByteLength diagnostic

        if diagnosticUnits <= 0L || diagnosticUnits > ModelCall.recoveryReserveUnits call then
            error callId ModelAttemptFailure.InvalidDiagnostic
        else
            protect callId (fun () ->
                use connection =
                    Store.openConnection SqliteOpenMode.ReadWrite (call |> ModelCall.agent |> Agent.store)

                use transaction = connection.BeginTransaction(false)
                let (Instant completedAtValue) = completedAt

                let updated =
                    Rows.execute
                        connection
                        transaction
                        "UPDATE model_attempts SET status = @status, completed_at = @completed_at, diagnostic = @diagnostic, diagnostic_utf8_bytes = @diagnostic_bytes WHERE call_id = @call_id AND status = 'authorized';"
                        [ "@status", box storedStatus
                          "@completed_at", box completedAtValue
                          "@diagnostic", box (ExactText.value diagnostic)
                          "@diagnostic_bytes", box diagnosticUnits
                          "@call_id", box (ModelCallId.toText callId) ]

                if updated <> 1 then
                    error callId ModelAttemptFailure.NotAuthorized
                else
                    settleResources connection transaction settlement completedAt callId

                    ModelCall.rejectInTransaction
                        connection
                        transaction
                        callId
                        completedAt
                        rejection
                        (ModelCall.responseReserveUnits call)
                        (ModelCall.recoveryReserveUnits call)
                        diagnosticUnits

                    transaction.Commit()

                    let status =
                        if String.Equals(storedStatus, "failed", StringComparison.Ordinal) then
                            ModelAttemptStatus.Failed diagnostic
                        else
                            ModelAttemptStatus.Lost diagnostic

                    Ok { attempt with statusValue = status })

    let recordFailed completedAt diagnostic usage attempt =
        let settlement =
            usage |> Option.map ResourceUsage.spendUnits |> ResourceSettlement.Observed

        recordTerminalWithoutResponse "failed" "model failure" settlement completedAt diagnostic attempt

    let internal recordNotStarted completedAt diagnostic attempt =
        recordTerminalWithoutResponse
            "failed"
            "model dispatch failure"
            ResourceSettlement.NotStarted
            completedAt
            diagnostic
            attempt

    let recordLost completedAt diagnostic usage attempt =
        let settlement =
            match usage with
            | Some value -> ResourceSettlement.Observed(Some(ResourceUsage.spendUnits value))
            | None -> ResourceSettlement.WorstCase

        recordTerminalWithoutResponse "lost" "model response lost" settlement completedAt diagnostic attempt

    let rejectReturned completedAt diagnostic attempt =
        let call = attempt.callValue
        let callId = ModelCall.id call

        match attempt.statusValue with
        | ModelAttemptStatus.Returned response ->
            protect callId (fun () ->
                use connection =
                    Store.openConnection SqliteOpenMode.ReadWrite (call |> ModelCall.agent |> Agent.store)

                use transaction = connection.BeginTransaction(false)

                let returned =
                    Rows.scalarInt64
                        connection
                        transaction
                        "SELECT COUNT(*) FROM model_attempts WHERE call_id = @call_id AND status = 'returned';"
                        [ "@call_id", box (ModelCallId.toText callId) ]

                if returned <> 1L then
                    error callId ModelAttemptFailure.NotReturned
                else
                    let rejection =
                        if ExactText.utf8ByteLength diagnostic > 0L then
                            ExactText.value diagnostic
                        else
                            "invalid proposal"

                    ModelCall.rejectInTransaction
                        connection
                        transaction
                        callId
                        completedAt
                        rejection
                        (ModelCall.responseReserveUnits call)
                        (ModelCall.recoveryReserveUnits call)
                        response.LongLength

                    transaction.Commit()
                    Ok())
        | _ -> error callId ModelAttemptFailure.NotReturned

    let internal abandonRecorded completedAt diagnostic call =
        let callId = ModelCall.id call
        let diagnosticUnits = ExactText.utf8ByteLength diagnostic

        if diagnosticUnits <= 0L || diagnosticUnits > ModelCall.recoveryReserveUnits call then
            error callId ModelAttemptFailure.InvalidDiagnostic
        else
            protect callId (fun () ->
                use connection =
                    Store.openConnection SqliteOpenMode.ReadWrite (call |> ModelCall.agent |> Agent.store)

                use transaction = connection.BeginTransaction(false)
                use callCommand = connection.CreateCommand()
                callCommand.Transaction <- transaction
                callCommand.CommandText <- "SELECT status FROM model_calls WHERE call_id = @call_id;"
                Rows.parameter callCommand "@call_id" (ModelCallId.toText callId)
                let callStatus = callCommand.ExecuteScalar()

                if isNull callStatus then
                    error callId ModelAttemptFailure.MissingCall
                elif not (String.Equals(Convert.ToString callStatus, "recorded", StringComparison.Ordinal)) then
                    transaction.Commit()
                    Ok()
                else
                    use attemptCommand = connection.CreateCommand()
                    attemptCommand.Transaction <- transaction

                    attemptCommand.CommandText <-
                        "SELECT status, response_byte_length FROM model_attempts WHERE call_id = @call_id;"

                    Rows.parameter attemptCommand "@call_id" (ModelCallId.toText callId)
                    use reader = attemptCommand.ExecuteReader()

                    let attemptState =
                        if not (reader.Read()) then
                            None
                        else
                            let status = reader.GetString(0)

                            let responseLength =
                                if reader.IsDBNull(1) then
                                    None
                                else
                                    Some(reader.GetInt64(1))

                            if reader.Read() then
                                invalidOp "a model call has duplicate attempts"

                            Some(status, responseLength)

                    reader.Close()

                    let retainedResultUnits =
                        match attemptState with
                        | None ->
                            match
                                ResourceLedger.settleModelInTransaction
                                    connection
                                    transaction
                                    (ModelCallId.toText callId)
                                    ResourceSettlement.NotStarted
                                    completedAt
                            with
                            | Ok() -> diagnosticUnits
                            | Error failure ->
                                invalidOp (sprintf "model resource abandonment failed: %A" failure.reason)
                        | Some("authorized", None) ->
                            let (Instant completedAtValue) = completedAt

                            let updated =
                                Rows.execute
                                    connection
                                    transaction
                                    "UPDATE model_attempts SET status = 'lost', completed_at = @completed_at, diagnostic = @diagnostic, diagnostic_utf8_bytes = @diagnostic_bytes WHERE call_id = @call_id AND status = 'authorized';"
                                    [ "@completed_at", box completedAtValue
                                      "@diagnostic", box (ExactText.value diagnostic)
                                      "@diagnostic_bytes", box diagnosticUnits
                                      "@call_id", box (ModelCallId.toText callId) ]

                            if updated <> 1 then
                                invalidOp "authorized model attempt changed during abandonment"

                            match
                                ResourceLedger.settleModelInTransaction
                                    connection
                                    transaction
                                    (ModelCallId.toText callId)
                                    ResourceSettlement.WorstCase
                                    completedAt
                            with
                            | Ok() -> diagnosticUnits
                            | Error failure ->
                                invalidOp (sprintf "model resource abandonment failed: %A" failure.reason)
                        | Some("returned", Some responseLength) when
                            responseLength >= 0L && responseLength <= ModelCall.responseReserveUnits call
                            ->
                            responseLength
                        | Some("failed", _)
                        | Some("lost", _) -> invalidOp "a terminal model attempt belongs to a recorded call"
                        | Some _ -> invalidOp "stored model attempt is invalid during abandonment"

                    ModelCall.rejectInTransaction
                        connection
                        transaction
                        callId
                        completedAt
                        (ExactText.value diagnostic)
                        (ModelCall.responseReserveUnits call)
                        (ModelCall.recoveryReserveUnits call)
                        retainedResultUnits

                    transaction.Commit()
                    Ok())
