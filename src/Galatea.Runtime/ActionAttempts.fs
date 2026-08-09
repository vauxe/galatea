namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

module internal ActionAttempts =

    exception private OperationAbort of OperationFailure

    let internal operationRecordOverheadUnits = 1024L

    let internal abort failure = raise (OperationAbort failure)

    let internal error actionId reason =
        Error { actionId = actionId; reason = reason }

    let internal protect actionId work =
        try
            work ()
        with
        | OperationAbort failure -> error actionId failure
        | :? InvalidOperationException as failure -> error actionId (OperationFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error actionId (OperationFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error actionId (OperationFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error actionId (OperationFailure.StorageFailure failure.Message)

    let internal outcomeText =
        function
        | InvocationOutcome.Returned -> "returned"
        | InvocationOutcome.Refused -> "refused"
        | InvocationOutcome.Uncertain -> "uncertain"

    let internal parseOutcome =
        function
        | "returned" -> InvocationOutcome.Returned
        | "refused" -> InvocationOutcome.Refused
        | "uncertain" -> InvocationOutcome.Uncertain
        | _ -> invalidOp "stored action invocation outcome is invalid"

    let internal settlementText =
        function
        | EffectSettlement.ProvenStopped -> "proven_stopped"
        | EffectSettlement.MayStillRun -> "may_still_run"

    let internal parseSettlement =
        function
        | "proven_stopped" -> EffectSettlement.ProvenStopped
        | "may_still_run" -> EffectSettlement.MayStillRun
        | _ -> invalidOp "stored action effect settlement is invalid"

    let internal repeatabilityText =
        function
        | RepeatabilityKind.Unsafe -> "unsafe"
        | RepeatabilityKind.Deduplicated -> "deduplicated"
        | RepeatabilityKind.ProvenSafe -> "proven_safe"

    let internal effectText =
        function
        | ActionEffectKind.ReadOnly -> "read_only"
        | ActionEffectKind.Mutating -> "mutating"

    let internal parseEffect =
        function
        | "read_only" -> ActionEffectKind.ReadOnly
        | "mutating" -> ActionEffectKind.Mutating
        | _ -> invalidOp "stored action effect kind is invalid"

    let internal recoveryText =
        function
        | RecoveryRule.ReconcileOnly -> "reconcile_only"
        | RecoveryRule.ReconcileOrRepeat -> "reconcile_or_repeat"

    let internal parseRecovery =
        function
        | "reconcile_only" -> RecoveryRule.ReconcileOnly
        | "reconcile_or_repeat" -> RecoveryRule.ReconcileOrRepeat
        | _ -> invalidOp "stored action recovery rule is invalid"

    let internal contentSize content =
        let mutable total = 0L
        let mutable overflowed = false

        let add value =
            if value < 0L || total > Int64.MaxValue - value then
                overflowed <- true
            else
                total <- total + value

        for part in StateContent.content content do
            match part with
            | AgentContent.Text text -> add (ExactText.utf8ByteLength text)
            | AgentContent.Media reference
            | AgentContent.Reference reference ->
                add (ExactContentRef.byteLength reference)

                match ExactContentRef.preview reference with
                | Some preview -> add (ExactText.utf8ByteLength preview)
                | None -> ()

        if overflowed then Int64.MaxValue else total

    let internal checkedAdd left right =
        if left < 0L || right < 0L || left > Int64.MaxValue - right then
            None
        else
            Some(left + right)

    let internal checkedMultiply left right =
        if left < 0L || right < 0L || (left <> 0L && right > Int64.MaxValue / left) then
            None
        else
            Some(left * right)

    let internal reservationIsSufficient (spec: ActionAttemptSpec) =
        let reservation = spec.reservation
        let resultMaximum = ActionAttemptLimits.maximumResultBytes spec.limits

        let resultRequired =
            checkedAdd operationRecordOverheadUnits resultMaximum
            |> Option.bind (fun value -> checkedAdd value (ActionAttemptLimits.maximumRunningHandleBytes spec.limits))

        let recoveryRequired = checkedAdd operationRecordOverheadUnits resultMaximum

        let notificationRequired =
            match spec.notificationRule, recoveryRequired with
            | None, _ -> Some 0L
            | Some _, Some perNotification ->
                checkedMultiply (ActionAttemptLimits.maximumNotifications spec.limits) perNotification
            | Some _, None -> None

        let notificationReserve =
            ActionReservation.total reservation
            - ActionReservation.result reservation
            - ActionReservation.recovery reservation

        match resultRequired, recoveryRequired, notificationRequired with
        | Some result, Some recovery, Some notifications ->
            ActionReservation.result reservation >= result
            && ActionReservation.recovery reservation >= recovery
            && notificationReserve >= notifications
        | _ -> false

    let internal attemptCapacity actionId (spec: ActionAttemptSpec) authorization =
        let mutable total = 256L
        let mutable overflowed = false

        let add value =
            match checkedAdd total value with
            | Some next -> total <- next
            | None -> overflowed <- true

        let addText value = add (int64 (Utf8.byteCount value))
        let binding = spec.binding

        addText (ActionId.toText actionId)
        addText (ActionBinding.adapter binding)
        addText (binding |> ActionBinding.implementation |> ContentDigest.toText)
        addText (ActionBinding.authority binding)
        addText (ActionBinding.credential binding)

        authorization
        |> DispatchAuthorization.dispatcherOwner
        |> DispatcherOwner.text
        |> addText

        authorization
        |> DispatchAuthorization.restrictionDigest
        |> ContentDigest.toText
        |> addText

        spec.repeatability
        |> Repeatability.evidence
        |> Option.iter (ExactText.value >> addText)

        spec.conflicts |> ConflictScope.keys |> List.iter addText
        spec.notificationRule |> Option.iter (contentSize >> add)

        if overflowed then Int64.MaxValue else total

    let internal originatingCapacity (connection: SqliteConnection) (transaction: SqliteTransaction) actionId =
        Rows.scalarInt64
            connection
            transaction
            "SELECT mc.total_capacity_units FROM actions a JOIN transitions t ON t.event_id = a.event_id JOIN model_calls mc ON mc.call_id = t.call_id WHERE a.action_id = @action_id;"
            [ "@action_id", box (ActionId.toText actionId) ]

    let internal ensureCapacity
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        actionId
        retainedIncrease
        openIncrease
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT ordinary_admission_units, retained_record_units, open_reserve_units, protected_reserve_units FROM resource_usage WHERE singleton = 1;"

        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "agent store is missing resource usage"

        let ordinary = reader.GetInt64(0)
        let retained = reader.GetInt64(1)
        let openReserve = reader.GetInt64(2)
        let protectedReserve = reader.GetInt64(3)

        if reader.Read() then
            invalidOp "agent store has duplicate resource usage"

        reader.Close()

        let required =
            checkedAdd ordinary retained
            |> Option.bind (fun value -> checkedAdd value openReserve)
            |> Option.bind (fun value -> checkedAdd value retainedIncrease)
            |> Option.bind (fun value -> checkedAdd value openIncrease)
            |> Option.bind (fun value -> checkedAdd value protectedReserve)

        match required with
        | Some value when value <= originatingCapacity connection transaction actionId -> ()
        | _ -> abort OperationFailure.CapacityExhausted

    let internal addAuthorizationUsage
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        retainedIncrease
        openIncrease
        =
        let updated =
            Rows.execute
                connection
                transaction
                "UPDATE resource_usage SET retained_record_units = retained_record_units + @retained_increase, open_reserve_units = open_reserve_units + @open_increase WHERE singleton = 1 AND retained_record_units <= @retained_ceiling AND open_reserve_units <= @open_ceiling;"
                [ "@retained_increase", box retainedIncrease
                  "@open_increase", box openIncrease
                  "@retained_ceiling", box (Int64.MaxValue - retainedIncrease)
                  "@open_ceiling", box (Int64.MaxValue - openIncrease) ]

        if updated <> 1 then
            invalidOp "action authorization accounting could not be applied"

    let internal validateReferences limits agent connection transaction content =
        let rec validate =
            function
            | [] -> ()
            | AgentContent.Text _ :: tail -> validate tail
            | AgentContent.Media reference :: tail
            | AgentContent.Reference reference :: tail ->
                match
                    Content.validateInTransaction
                        ContentOperation.Validate
                        limits.maxReferencedBytes
                        (Agent.store agent)
                        connection
                        transaction
                        reference
                with
                | Ok _ -> validate tail
                | Error failure -> abort (OperationFailure.InvalidContentReference failure.reason)

        validate (StateContent.content content)

    let internal validateContent limits agent connection transaction content =
        let parts = StateContent.content content

        match AgentContent.validate limits parts with
        | Error failure -> abort (OperationFailure.InvalidContent failure)
        | Ok() -> ()

        validateReferences limits agent connection transaction content
        let contentId = Canonical.contentId parts
        Rows.insertContent connection transaction limits contentId parts
        contentId

    let internal actionRow limits agent (connection: SqliteConnection) (transaction: SqliteTransaction) actionId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT a.thread_id, a.content_id, a.status, t.revision FROM actions a JOIN threads t ON t.thread_id = a.thread_id WHERE a.action_id = @action_id;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            abort OperationFailure.MissingAction

        let threadId =
            ThreadId.tryParse (reader.GetString(0))
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored action thread: %A" failure))

        let contentId = reader.GetString(1)
        let status = reader.GetString(2)

        let revision =
            Revision.tryCreate (reader.GetInt64(3))
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "invalid stored action thread revision: %A" failure))

        if reader.Read() then
            invalidOp "an action identity has duplicate rows"

        reader.Close()

        let request =
            Rows.loadContent connection transaction limits contentId
            |> StateContent.tryCreate limits
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored action request: %A" failure))

        threadId, revision, request, status

    let internal actionReserves (connection: SqliteConnection) (transaction: SqliteTransaction) actionId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT open_reserve_units, recovery_reserve_units FROM actions WHERE action_id = @action_id;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            abort OperationFailure.MissingAction

        let values = reader.GetInt64(0), reader.GetInt64(1)

        if reader.Read() then
            invalidOp "an action identity has duplicate resource rows"

        values

    let openToolAction limits agent actionId =
        protect actionId (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (agent |> Agent.store)

            use transaction = connection.BeginTransaction(true)
            let _, _, input, _ = actionRow limits agent connection transaction actionId
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT intent_kind, tool_name, tool_digest FROM actions WHERE action_id = @action_id;"

            Rows.parameter command "@action_id" (ActionId.toText actionId)
            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                abort OperationFailure.MissingAction

            if
                not (String.Equals(reader.GetString(0), "tool_call", StringComparison.Ordinal))
                || reader.IsDBNull(1)
                || reader.IsDBNull(2)
            then
                abort OperationFailure.NotToolAction

            let name =
                ExactText.tryCreate 256L (reader.GetString(1))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored tool name: %A" failure))
                |> NonBlankText.tryCreate
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored tool name: %A" failure))

            let digest =
                ContentDigest.tryParse (reader.GetString(2))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored tool contract digest: %A" failure))

            if reader.Read() then
                invalidOp "an action identity has duplicate tool rows"

            reader.Close()
            transaction.Commit()

            Ok(CommittedToolAction.create actionId (ToolContractKey.create name digest) input))

    let openWorkingDirectory agent actionId =
        protect actionId (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (agent |> Agent.store)

            use transaction = connection.BeginTransaction(true)
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT working_directory, working_directory_utf8_bytes FROM actions WHERE action_id = @action_id;"

            Rows.parameter command "@action_id" (ActionId.toText actionId)
            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                abort OperationFailure.MissingAction

            let value = reader.GetString(0)
            let storedBytes = reader.GetInt64(1)

            let directory =
                ExactText.tryCreate storedBytes value
                |> Result.toOption
                |> Option.bind (NonBlankText.tryCreate >> Result.toOption)
                |> Option.defaultWith (fun () -> invalidOp "stored action working directory is invalid")

            if ExactText.utf8ByteLength (NonBlankText.text directory) <> storedBytes then
                invalidOp "stored action working-directory length is inconsistent"

            if reader.Read() then
                invalidOp "an action identity has duplicate working directories"

            transaction.Commit()
            Ok directory)

    let internal storedRepeatability kind evidence byteLength =
        match kind with
        | "unsafe" ->
            if Option.isSome evidence || Option.isSome byteLength then
                invalidOp "an unsafe action attempt has repeatability evidence"

            Repeatability.unsafeToRepeat
        | "deduplicated"
        | "proven_safe" ->
            match evidence, byteLength with
            | Some value, Some expectedBytes when int64 (Utf8.byteCount value) = expectedBytes ->
                let result =
                    if String.Equals(kind, "deduplicated", StringComparison.Ordinal) then
                        Repeatability.tryDeduplicated value
                    else
                        Repeatability.tryProvenSafe value

                result
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored repeatability evidence: %A" failure))
            | _ -> invalidOp "stored repeatability evidence is incomplete"
        | _ -> invalidOp "stored action repeatability kind is invalid"

    let internal loadConflictScope
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        actionId
        attemptNumber
        kind
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT conflict_key FROM action_attempt_conflicts WHERE action_id = @action_id AND attempt_number = @attempt_number ORDER BY conflict_key;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        Rows.parameter command "@attempt_number" attemptNumber
        use reader = command.ExecuteReader()
        let keys = ResizeArray<string>()

        while reader.Read() do
            keys.Add(reader.GetString(0))

        match kind with
        | "broad" when keys.Count = 0 -> ConflictScope.broad
        | "broad" -> invalidOp "a broad action attempt has named conflict keys"
        | "known" ->
            ConflictScope.tryKnown Int32.MaxValue (List.ofSeq keys)
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "invalid stored action conflict scope: %A" failure))
        | _ -> invalidOp "stored action conflict kind is invalid"

    let internal loadAttempt
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        actionId
        attemptNumber
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT attempt_kind, target_attempt_number, request_content_id, adapter, implementation_digest, authority_binding, credential_binding, dispatcher_generation, dispatcher_owner, restriction_revision, restriction_digest, effect_kind, repeatability_kind, repeatability_evidence, repeatability_evidence_utf8_bytes, conflict_kind, recovery_kind, maximum_result_bytes, maximum_running_handle_bytes, maximum_notifications, maximum_recovery_attempts, disclosure_limit_units, disclosure_protected_units, time_limit_units, time_protected_units, retry_limit_units, retry_protected_units, spend_limit_units, spend_protected_units, maximum_attempt_milliseconds, maximum_attempt_spend, notification_rule_content_id, authorized_at, total_reserved_units, result_reserved_units, recovery_reserved_units FROM action_attempts WHERE action_id = @action_id AND attempt_number = @attempt_number;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        Rows.parameter command "@attempt_number" attemptNumber
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let attemptKind = reader.GetString(0)

            let targetAttempt =
                if reader.IsDBNull(1) then
                    None
                else
                    Some(reader.GetInt64(1))

            let requestContentId = reader.GetString(2)
            let adapter = reader.GetString(3)

            let implementation =
                ContentDigest.tryParse (reader.GetString(4))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored action implementation digest: %A" failure))

            let authority = reader.GetString(5)
            let credential = reader.GetString(6)
            let dispatcherGeneration = reader.GetInt64(7)

            let dispatcherOwner =
                DispatcherOwner.tryCreate (reader.GetString(8))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored dispatcher owner: %A" failure))

            let restrictionRevision = reader.GetInt64(9)

            let restrictionDigest =
                ContentDigest.tryParse (reader.GetString(10))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored restriction digest: %A" failure))

            let effect = parseEffect (reader.GetString(11))
            let repeatabilityKind = reader.GetString(12)

            let repeatabilityEvidence =
                if reader.IsDBNull(13) then
                    None
                else
                    Some(reader.GetString(13))

            let repeatabilityBytes =
                if reader.IsDBNull(14) then
                    None
                else
                    Some(reader.GetInt64(14))

            let conflictKind = reader.GetString(15)
            let recovery = parseRecovery (reader.GetString(16))
            let maximumResultBytes = reader.GetInt64(17)
            let maximumRunningHandleBytes = reader.GetInt64(18)
            let maximumNotifications = reader.GetInt64(19)
            let maximumRecoveryAttempts = reader.GetInt64(20)

            let storedLimit maximumIndex protectedIndex =
                ResourceLimit.tryCreate (reader.GetInt64(maximumIndex)) (reader.GetInt64(protectedIndex))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored action resource limit is invalid: %A" failure))

            let resources =
                ActionResourceLimits.tryCreate
                    (storedLimit 21 22)
                    (storedLimit 23 24)
                    (storedLimit 25 26)
                    (storedLimit 27 28)
                    (reader.GetInt64(29))
                    (reader.GetInt64(30))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored action resource budget is invalid: %A" failure))

            let notificationRuleContentId =
                if reader.IsDBNull(31) then
                    None
                else
                    Some(reader.GetString(31))

            let authorizedAt = Instant(reader.GetInt64(32))
            let totalReserved = reader.GetInt64(33)
            let resultReserved = reader.GetInt64(34)
            let recoveryReserved = reader.GetInt64(35)

            if reader.Read() then
                invalidOp "an action attempt identity has duplicate rows"

            reader.Close()

            let kind =
                match attemptKind, targetAttempt with
                | "initial", None -> ActionAttemptKind.Initial
                | "recovery", Some target -> ActionAttemptKind.Recovery target
                | _ -> invalidOp "stored action attempt kind is inconsistent"

            let request =
                Rows.loadContent connection transaction limits requestContentId
                |> StateContent.tryCreate limits
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored action attempt request: %A" failure))

            let binding =
                ActionBinding.tryCreate adapter implementation authority credential
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored action binding: %A" failure))

            let repeatability =
                storedRepeatability repeatabilityKind repeatabilityEvidence repeatabilityBytes

            let conflicts =
                loadConflictScope connection transaction actionId attemptNumber conflictKind

            let attemptLimits =
                ActionAttemptLimits.tryCreate
                    maximumResultBytes
                    maximumRunningHandleBytes
                    maximumNotifications
                    maximumRecoveryAttempts
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored action attempt limits: %A" failure))

            let reservation =
                ActionReservation.tryCreate totalReserved resultReserved recoveryReserved
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored action reservation: %A" failure))

            let notificationRule =
                notificationRuleContentId
                |> Option.map (fun contentId ->
                    Rows.loadContent connection transaction limits contentId
                    |> StateContent.tryCreate limits
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored notification rule: %A" failure)))

            let spec =
                { binding = binding
                  effect = effect
                  repeatability = repeatability
                  conflicts = conflicts
                  recovery = recovery
                  limits = attemptLimits
                  resources = resources
                  reservation = reservation
                  notificationRule = notificationRule
                  authorizedAt = authorizedAt }

            let authorization =
                DispatchAuthorization.create
                    (Agent.id agent)
                    dispatcherOwner
                    dispatcherGeneration
                    authority
                    restrictionRevision
                    restrictionDigest

            Some(ActionAttempt.create agent actionId attemptNumber kind request spec authorization)

    let internal sameAttempt left right =
        ActionAttempt.action left = ActionAttempt.action right
        && ActionAttempt.number left = ActionAttempt.number right
        && ActionAttempt.kind left = ActionAttempt.kind right
        && ActionAttempt.request left = ActionAttempt.request right
        && ActionAttempt.spec left = ActionAttempt.spec right
        && ActionAttempt.authorization left = ActionAttempt.authorization right

    let internal sameAuthorization left right =
        let leftSpec = ActionAttempt.spec left
        let rightSpec = ActionAttempt.spec right

        ActionAttempt.action left = ActionAttempt.action right
        && ActionAttempt.number left = ActionAttempt.number right
        && ActionAttempt.kind left = ActionAttempt.kind right
        && ActionAttempt.request left = ActionAttempt.request right
        && leftSpec.binding = rightSpec.binding
        && leftSpec.effect = rightSpec.effect
        && leftSpec.repeatability = rightSpec.repeatability
        && leftSpec.conflicts = rightSpec.conflicts
        && leftSpec.recovery = rightSpec.recovery
        && leftSpec.limits = rightSpec.limits
        && leftSpec.resources = rightSpec.resources
        && leftSpec.reservation = rightSpec.reservation
        && leftSpec.notificationRule = rightSpec.notificationRule

    let internal insertAttempt
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        actionId
        number
        kind
        request
        spec
        authorization
        =
        if DispatchAuthorization.agent authorization <> Agent.id agent then
            invalidOp "action authorization belongs to another agent"

        if
            not (
                String.Equals(
                    DispatchAuthorization.authority authorization,
                    ActionBinding.authority spec.binding,
                    StringComparison.Ordinal
                )
            )
        then
            invalidOp "action authorization names a different authority binding"

        let requestContentId = Canonical.contentId (StateContent.content request)

        let notificationRuleContentId =
            spec.notificationRule
            |> Option.map (validateContent limits agent connection transaction)

        let attemptKind, targetAttempt =
            match kind with
            | ActionAttemptKind.Initial -> "initial", box DBNull.Value
            | ActionAttemptKind.Recovery target -> "recovery", box target

        let repeatabilityKind = Repeatability.kind spec.repeatability |> repeatabilityText

        let repeatabilityEvidence, repeatabilityBytes =
            match Repeatability.evidence spec.repeatability with
            | None -> box DBNull.Value, box DBNull.Value
            | Some evidence -> box (ExactText.value evidence), box (ExactText.utf8ByteLength evidence)

        let conflictKind =
            if ConflictScope.isBroad spec.conflicts then
                "broad"
            else
                "known"

        let (Instant authorizedAt) = spec.authorizedAt

        Rows.execute
            connection
            transaction
            "INSERT INTO action_attempts(action_id, attempt_number, attempt_kind, target_attempt_number, request_content_id, adapter, implementation_digest, authority_binding, credential_binding, dispatcher_generation, dispatcher_owner, restriction_revision, restriction_digest, effect_kind, repeatability_kind, repeatability_evidence, repeatability_evidence_utf8_bytes, conflict_kind, recovery_kind, maximum_result_bytes, maximum_running_handle_bytes, maximum_notifications, maximum_recovery_attempts, disclosure_limit_units, disclosure_protected_units, time_limit_units, time_protected_units, retry_limit_units, retry_protected_units, spend_limit_units, spend_protected_units, maximum_attempt_milliseconds, maximum_attempt_spend, notification_rule_content_id, authorized_at, total_reserved_units, result_reserved_units, recovery_reserved_units) VALUES (@action_id, @attempt_number, @attempt_kind, @target_attempt_number, @request_content_id, @adapter, @implementation_digest, @authority_binding, @credential_binding, @dispatcher_generation, @dispatcher_owner, @restriction_revision, @restriction_digest, @effect_kind, @repeatability_kind, @repeatability_evidence, @repeatability_evidence_utf8_bytes, @conflict_kind, @recovery_kind, @maximum_result_bytes, @maximum_running_handle_bytes, @maximum_notifications, @maximum_recovery_attempts, @disclosure_limit_units, @disclosure_protected_units, @time_limit_units, @time_protected_units, @retry_limit_units, @retry_protected_units, @spend_limit_units, @spend_protected_units, @maximum_attempt_milliseconds, @maximum_attempt_spend, @notification_rule_content_id, @authorized_at, @total_reserved_units, @result_reserved_units, @recovery_reserved_units);"
            [ "@action_id", box (ActionId.toText actionId)
              "@attempt_number", box number
              "@attempt_kind", box attemptKind
              "@target_attempt_number", targetAttempt
              "@request_content_id", box requestContentId
              "@adapter", box (ActionBinding.adapter spec.binding)
              "@implementation_digest", box (spec.binding |> ActionBinding.implementation |> ContentDigest.toText)
              "@authority_binding", box (ActionBinding.authority spec.binding)
              "@credential_binding", box (ActionBinding.credential spec.binding)
              "@dispatcher_generation", box (DispatchAuthorization.dispatcherGeneration authorization)
              "@dispatcher_owner", box (authorization |> DispatchAuthorization.dispatcherOwner |> DispatcherOwner.text)
              "@restriction_revision", box (DispatchAuthorization.restrictionRevision authorization)
              "@restriction_digest",
              box (authorization |> DispatchAuthorization.restrictionDigest |> ContentDigest.toText)
              "@effect_kind", box (effectText spec.effect)
              "@repeatability_kind", box repeatabilityKind
              "@repeatability_evidence", repeatabilityEvidence
              "@repeatability_evidence_utf8_bytes", repeatabilityBytes
              "@conflict_kind", box conflictKind
              "@recovery_kind", box (recoveryText spec.recovery)
              "@maximum_result_bytes", box (ActionAttemptLimits.maximumResultBytes spec.limits)
              "@maximum_running_handle_bytes", box (ActionAttemptLimits.maximumRunningHandleBytes spec.limits)
              "@maximum_notifications", box (ActionAttemptLimits.maximumNotifications spec.limits)
              "@maximum_recovery_attempts", box (ActionAttemptLimits.maximumRecoveryAttempts spec.limits)
              "@disclosure_limit_units",
              box (
                  spec.resources
                  |> ActionResourceLimits.limit ResourceKind.Disclosure
                  |> ResourceLimit.maximum
              )
              "@disclosure_protected_units",
              box (
                  spec.resources
                  |> ActionResourceLimits.limit ResourceKind.Disclosure
                  |> ResourceLimit.protectedUnits
              )
              "@time_limit_units",
              box (
                  spec.resources
                  |> ActionResourceLimits.limit ResourceKind.ExternalTime
                  |> ResourceLimit.maximum
              )
              "@time_protected_units",
              box (
                  spec.resources
                  |> ActionResourceLimits.limit ResourceKind.ExternalTime
                  |> ResourceLimit.protectedUnits
              )
              "@retry_limit_units",
              box (
                  spec.resources
                  |> ActionResourceLimits.limit ResourceKind.Retry
                  |> ResourceLimit.maximum
              )
              "@retry_protected_units",
              box (
                  spec.resources
                  |> ActionResourceLimits.limit ResourceKind.Retry
                  |> ResourceLimit.protectedUnits
              )
              "@spend_limit_units",
              box (
                  spec.resources
                  |> ActionResourceLimits.limit ResourceKind.Spend
                  |> ResourceLimit.maximum
              )
              "@spend_protected_units",
              box (
                  spec.resources
                  |> ActionResourceLimits.limit ResourceKind.Spend
                  |> ResourceLimit.protectedUnits
              )
              "@maximum_attempt_milliseconds", box (ActionResourceLimits.maximumAttemptMilliseconds spec.resources)
              "@maximum_attempt_spend", box (ActionResourceLimits.maximumAttemptSpend spec.resources)
              "@notification_rule_content_id",
              notificationRuleContentId
              |> Option.map box
              |> Option.defaultValue (box DBNull.Value)
              "@authorized_at", box authorizedAt
              "@total_reserved_units", box (ActionReservation.total spec.reservation)
              "@result_reserved_units", box (ActionReservation.result spec.reservation)
              "@recovery_reserved_units", box (ActionReservation.recovery spec.reservation) ]
        |> ignore

        for key in ConflictScope.keys spec.conflicts do
            Rows.execute
                connection
                transaction
                "INSERT INTO action_attempt_conflicts(action_id, attempt_number, conflict_key) VALUES (@action_id, @attempt_number, @conflict_key);"
                [ "@action_id", box (ActionId.toText actionId)
                  "@attempt_number", box number
                  "@conflict_key", box key ]
            |> ignore

        ActionAttempt.create agent actionId number kind request spec authorization

    let internal tryConflictingAction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        actionId
        requestedScope
        =
        let find predicate conflictKey =
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                sprintf
                    "SELECT a.action_id FROM actions a JOIN action_attempts t ON t.action_id = a.action_id AND t.attempt_number = 1 WHERE a.action_id <> @action_id AND a.status IN ('authorized', 'open') AND %s ORDER BY a.history_position LIMIT 1;"
                    predicate

            Rows.parameter command "@action_id" (ActionId.toText actionId)

            conflictKey |> Option.iter (Rows.parameter command "@conflict_key")

            match command.ExecuteScalar() with
            | :? string as identity ->
                ActionId.tryParse identity
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored conflicting action identity is invalid: %A" failure))
                |> Some
            | _ -> None

        if ConflictScope.isBroad requestedScope then
            find
                "t.conflict_kind = 'broad' OR EXISTS (SELECT 1 FROM action_attempt_conflicts c WHERE c.action_id = t.action_id AND c.attempt_number = t.attempt_number)"
                None
        else
            match ConflictScope.keys requestedScope with
            | [] -> None
            | keys ->
                match find "t.conflict_kind = 'broad'" None with
                | Some blocker -> Some blocker
                | None ->
                    keys
                    |> List.tryPick (fun key ->
                        find
                            "EXISTS (SELECT 1 FROM action_attempt_conflicts c WHERE c.action_id = t.action_id AND c.attempt_number = t.attempt_number AND c.conflict_key = @conflict_key)"
                            (Some key))

    let internal authorizeInitialInTransaction
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        actionId
        spec
        authorization
        =
        protect actionId (fun () ->
            let _, _, request, status = actionRow limits agent connection transaction actionId

            match loadAttempt limits agent connection transaction actionId 1L with
            | Some existing ->
                let expected =
                    ActionAttempt.create agent actionId 1L ActionAttemptKind.Initial request spec authorization

                if
                    sameAuthorization existing expected
                    && (String.Equals(status, "authorized", StringComparison.Ordinal)
                        || String.Equals(status, "open", StringComparison.Ordinal)
                        || String.Equals(status, "settled", StringComparison.Ordinal))
                then
                    Ok(ActionAttemptRecord.create existing ActionAttemptDisposition.Existing)
                else
                    abort OperationFailure.AttemptExists
            | None ->
                if not (String.Equals(status, "recorded", StringComparison.Ordinal)) then
                    abort OperationFailure.ActionNotDispatchable

                if not (reservationIsSufficient spec) then
                    abort OperationFailure.CapacityExhausted

                match tryConflictingAction connection transaction actionId spec.conflicts with
                | Some blocker -> abort (OperationFailure.ConflictingAction blocker)
                | None -> ()

                let attemptUnits = attemptCapacity actionId spec authorization
                let openReserve = ActionReservation.total spec.reservation
                ensureCapacity connection transaction actionId attemptUnits openReserve

                match
                    ResourceLedger.reserveActionInTransaction
                        connection
                        transaction
                        actionId
                        1L
                        (contentSize request)
                        spec.resources
                        spec.authorizedAt
                with
                | Ok() -> ()
                | Error { reason = ResourceFailure.Exhausted kind } -> abort (OperationFailure.ResourceExhausted kind)
                | Error failure -> invalidOp (sprintf "action resource reservation failed: %A" failure.reason)

                let attempt =
                    insertAttempt
                        limits
                        agent
                        connection
                        transaction
                        actionId
                        1L
                        ActionAttemptKind.Initial
                        request
                        spec
                        authorization

                let updated =
                    Rows.execute
                        connection
                        transaction
                        "UPDATE actions SET status = 'authorized', open_reserve_units = @open_reserve, recovery_reserve_units = @recovery_reserve WHERE action_id = @action_id AND status = 'recorded' AND open_reserve_units = 0 AND recovery_reserve_units = 0;"
                        [ "@open_reserve", box openReserve
                          "@recovery_reserve", box (ActionReservation.recovery spec.reservation)
                          "@action_id", box (ActionId.toText actionId) ]

                if updated <> 1 then
                    invalidOp "recorded action could not become authorized"

                addAuthorizationUsage connection transaction attemptUnits openReserve

                Ok(ActionAttemptRecord.create attempt ActionAttemptDisposition.Created))
