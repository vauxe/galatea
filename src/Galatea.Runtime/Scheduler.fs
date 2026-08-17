namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type ScheduledWorkKind =
    | Event
    | Action
    | Reminder
    | Recovery

module internal ScheduledWorkKind =

    let all =
        [ ScheduledWorkKind.Event
          ScheduledWorkKind.Action
          ScheduledWorkKind.Reminder
          ScheduledWorkKind.Recovery ]

    let text =
        function
        | ScheduledWorkKind.Event -> "event"
        | ScheduledWorkKind.Action -> "action"
        | ScheduledWorkKind.Reminder -> "reminder"
        | ScheduledWorkKind.Recovery -> "recovery"

    let parse =
        function
        | "event" -> ScheduledWorkKind.Event
        | "action" -> ScheduledWorkKind.Action
        | "reminder" -> ScheduledWorkKind.Reminder
        | "recovery" -> ScheduledWorkKind.Recovery
        | _ -> invalidOp "stored scheduler work kind is invalid"

    let after =
        function
        | None -> all
        | Some last ->
            let kinds = all |> List.toArray
            let index = kinds |> Array.findIndex ((=) last)

            [ for offset in 1 .. kinds.Length do
                  yield kinds[(index + offset) % kinds.Length] ]

[<RequireQualifiedAccess>]
type SchedulerCandidateError =
    | MissingIdentity
    | InvalidIdentity
    | IdentityTooLarge
    | InvalidPosition
    | InvalidVersion

type SchedulerCandidate =
    private
        { kindValue: ScheduledWorkKind
          identityValue: string
          positionValue: int64
          versionValue: int64
          dueAtValue: Instant option }

module SchedulerCandidate =

    [<Literal>]
    let maximumIdentityUtf8Bytes = 256L

    let tryCreate kind identity position version dueAt =
        if String.IsNullOrWhiteSpace identity then
            Error SchedulerCandidateError.MissingIdentity
        else
            match ExactText.tryCreate maximumIdentityUtf8Bytes identity with
            | Error ContentError.InvalidText -> Error SchedulerCandidateError.InvalidIdentity
            | Error _ -> Error SchedulerCandidateError.IdentityTooLarge
            | Ok _ when position <= 0L -> Error SchedulerCandidateError.InvalidPosition
            | Ok _ when version < 0L -> Error SchedulerCandidateError.InvalidVersion
            | Ok _ ->
                Ok
                    { kindValue = kind
                      identityValue = identity
                      positionValue = position
                      versionValue = version
                      dueAtValue = dueAt }

    let kind candidate = candidate.kindValue
    let identity candidate = candidate.identityValue
    let position candidate = candidate.positionValue
    let version candidate = candidate.versionValue
    let dueAt candidate = candidate.dueAtValue

[<RequireQualifiedAccess>]
type SchedulerLimit =
    | Candidates
    | BlockerBytes

[<RequireQualifiedAccess>]
type SchedulerLimitsError = Invalid of SchedulerLimit

type SchedulerLimits =
    private
        { maximumCandidatesValue: int
          maximumBlockerUtf8BytesValue: int64 }

module SchedulerLimits =

    let tryCreate maximumCandidates maximumBlockerUtf8Bytes =
        if maximumCandidates <= 0 then
            Error(SchedulerLimitsError.Invalid SchedulerLimit.Candidates)
        elif maximumBlockerUtf8Bytes <= 0L then
            Error(SchedulerLimitsError.Invalid SchedulerLimit.BlockerBytes)
        else
            Ok
                { maximumCandidatesValue = maximumCandidates
                  maximumBlockerUtf8BytesValue = maximumBlockerUtf8Bytes }

    let maximumCandidates limits = limits.maximumCandidatesValue
    let maximumBlockerUtf8Bytes limits = limits.maximumBlockerUtf8BytesValue

[<RequireQualifiedAccess>]
type SchedulerBlockerError =
    | Missing
    | InvalidText
    | TooLarge

type SchedulerBlocker =
    private
        { reasonValue: NonBlankText
          retryAtValue: Instant option }

module SchedulerBlocker =

    let tryCreate limits reason retryAt =
        if String.IsNullOrWhiteSpace reason then
            Error SchedulerBlockerError.Missing
        else
            match ExactText.tryCreate (SchedulerLimits.maximumBlockerUtf8Bytes limits) reason with
            | Error ContentError.InvalidText -> Error SchedulerBlockerError.InvalidText
            | Error _ -> Error SchedulerBlockerError.TooLarge
            | Ok text ->
                match NonBlankText.tryCreate text with
                | Error _ -> Error SchedulerBlockerError.Missing
                | Ok value ->
                    Ok
                        { reasonValue = value
                          retryAtValue = retryAt }

    let reason blocker = blocker.reasonValue
    let retryAt blocker = blocker.retryAtValue

[<RequireQualifiedAccess>]
type SchedulerClaimDisposition =
    | Created
    | Existing

type SchedulerClaim =
    private
        { agentValue: AgentId
          turnNumberValue: int64
          candidateValue: SchedulerCandidate
          selectedAtValue: Instant
          dispositionValue: SchedulerClaimDisposition }

module SchedulerClaim =

    let internal create agent turn candidate selectedAt disposition =
        { agentValue = agent
          turnNumberValue = turn
          candidateValue = candidate
          selectedAtValue = selectedAt
          dispositionValue = disposition }

    let internal agent claim = claim.agentValue
    let turnNumber claim = claim.turnNumberValue
    let candidate claim = claim.candidateValue
    let selectedAt claim = claim.selectedAtValue
    let disposition claim = claim.dispositionValue

[<RequireQualifiedAccess>]
type SchedulerFailure =
    | CandidateLimitExceeded
    | DuplicateCandidate
    | CandidateConflict
    | StaleCandidate
    | TurnExhausted
    | TurnMismatch
    | InvalidRetryTime
    | MissingState
    | Dispatcher of DispatcherFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type SchedulerError =
    { turnNumber: int64 option
      workKind: ScheduledWorkKind option
      workIdentity: string option
      reason: SchedulerFailure }

exception private SchedulerAbort of SchedulerError

type internal SchedulerKindCursor =
    { lastPosition: int64
      lastIdentity: string
      ceilingPosition: int64
      ceilingIdentity: string }

type internal SchedulerCursor =
    { lastKind: ScheduledWorkKind option
      byKind: Map<ScheduledWorkKind, SchedulerKindCursor> }

module internal SchedulerSelection =

    let initial =
        { lastKind = None
          byKind =
            ScheduledWorkKind.all
            |> List.map (fun kind ->
                kind,
                { lastPosition = 0L
                  lastIdentity = ""
                  ceilingPosition = 0L
                  ceilingIdentity = "" })
            |> Map.ofList }

    let private compareKey (leftPosition, leftIdentity) (rightPosition, rightIdentity) =
        let position = compare leftPosition rightPosition

        if position <> 0 then
            position
        else
            StringComparer.Ordinal.Compare(leftIdentity, rightIdentity)

    let private candidateKey candidate =
        SchedulerCandidate.position candidate, SchedulerCandidate.identity candidate

    let private chooseInKind cursor kind candidates =
        let ordered =
            candidates
            |> List.filter (fun candidate -> SchedulerCandidate.kind candidate = kind)
            |> List.sortWith (fun left right -> compareKey (candidateKey left) (candidateKey right))

        match ordered with
        | [] -> None
        | _ ->
            let kindCursor =
                cursor.byKind
                |> Map.tryFind kind
                |> Option.defaultWith (fun () -> invalidOp "scheduler cursor is missing a work kind")

            let startSweep () =
                let selected = List.head ordered
                let ceiling = ordered |> List.last |> candidateKey
                let selectedPosition, selectedIdentity = candidateKey selected
                let ceilingPosition, ceilingIdentity = ceiling

                selected,
                { lastPosition = selectedPosition
                  lastIdentity = selectedIdentity
                  ceilingPosition = ceilingPosition
                  ceilingIdentity = ceilingIdentity }

            if kindCursor.ceilingPosition = 0L then
                Some(startSweep ())
            else
                let prior = kindCursor.lastPosition, kindCursor.lastIdentity
                let ceiling = kindCursor.ceilingPosition, kindCursor.ceilingIdentity

                match
                    ordered
                    |> List.tryFind (fun candidate ->
                        let key = candidateKey candidate
                        compareKey key prior > 0 && compareKey key ceiling <= 0)
                with
                | Some selected ->
                    let position, identity = candidateKey selected

                    Some(
                        selected,
                        { kindCursor with
                            lastPosition = position
                            lastIdentity = identity }
                    )
                | None -> Some(startSweep ())

    let choose cursor candidates =
        let selected =
            ScheduledWorkKind.after cursor.lastKind
            |> List.tryPick (fun kind -> chooseInKind cursor kind candidates)

        selected
        |> Option.map (fun (candidate, kindCursor) ->
            let kind = SchedulerCandidate.kind candidate

            let next =
                { lastKind = Some kind
                  byKind = Map.add kind kindCursor cursor.byKind }

            candidate, next)

module Scheduler =

    let private candidateFields candidate =
        Some(SchedulerCandidate.kind candidate), Some(SchedulerCandidate.identity candidate)

    let private error turn candidate reason =
        let kind, identity =
            candidate |> Option.map candidateFields |> Option.defaultValue (None, None)

        { turnNumber = turn
          workKind = kind
          workIdentity = identity
          reason = reason }

    let private abort turn candidate reason =
        raise (SchedulerAbort(error turn candidate reason))

    let private withDispatcher dispatcher turn candidate work =
        match Dispatcher.beginAuthorization dispatcher with
        | Error failure -> Error(error turn candidate (SchedulerFailure.Dispatcher failure.reason))
        | Ok operationLease ->
            use _operationLease = operationLease
            work (Dispatcher.agent dispatcher)

    let private protect turn candidate work =
        try
            work ()
        with
        | SchedulerAbort failure -> Error failure
        | :? InvalidOperationException as failure ->
            Error(error turn candidate (SchedulerFailure.CorruptStore failure.Message))
        | :? SqliteException as failure -> Error(error turn candidate (SchedulerFailure.StorageFailure failure.Message))
        | :? IOException as failure -> Error(error turn candidate (SchedulerFailure.StorageFailure failure.Message))
        | :? UnauthorizedAccessException as failure ->
            Error(error turn candidate (SchedulerFailure.StorageFailure failure.Message))

    let private instantValue (Instant value) = value

    let private optionalInstantValue = Option.map instantValue

    let private ensureCurrent dispatcher turn candidate connection transaction =
        if not (Dispatcher.isCurrentInTransaction connection transaction dispatcher) then
            abort turn candidate (SchedulerFailure.Dispatcher DispatcherFailure.NotActive)

    let private storedCandidate kind identity position version dueAt =
        SchedulerCandidate.tryCreate kind identity position version (dueAt |> Option.map Instant)
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored scheduler candidate: %A" failure))

    let private loadCursor (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use state = connection.CreateCommand()
        state.Transaction <- transaction
        state.CommandText <- "SELECT turn_number, last_kind FROM scheduler_state WHERE singleton = 1;"
        use stateReader = state.ExecuteReader()

        if not (stateReader.Read()) then
            abort None None SchedulerFailure.MissingState

        let turnNumber = stateReader.GetInt64(0)

        let lastKind =
            if stateReader.IsDBNull(1) then
                None
            else
                Some(ScheduledWorkKind.parse (stateReader.GetString(1)))

        if stateReader.Read() then
            invalidOp "scheduler state has duplicate rows"

        stateReader.Close()
        use cursors = connection.CreateCommand()
        cursors.Transaction <- transaction

        cursors.CommandText <-
            "SELECT work_kind, last_position, last_identity, ceiling_position, ceiling_identity FROM scheduler_cursors;"

        use cursorReader = cursors.ExecuteReader()
        let mutable byKind = Map.empty

        while cursorReader.Read() do
            let kind = ScheduledWorkKind.parse (cursorReader.GetString(0))

            if Map.containsKey kind byKind then
                invalidOp "scheduler cursor has duplicate work kinds"

            byKind <-
                Map.add
                    kind
                    { lastPosition = cursorReader.GetInt64(1)
                      lastIdentity = cursorReader.GetString(2)
                      ceilingPosition = cursorReader.GetInt64(3)
                      ceilingIdentity = cursorReader.GetString(4) }
                    byKind

        if byKind.Count <> ScheduledWorkKind.all.Length then
            abort None None SchedulerFailure.MissingState

        turnNumber, { lastKind = lastKind; byKind = byKind }

    let internal collectionCursorInTransaction connection transaction =
        try
            loadCursor connection transaction |> snd
        with SchedulerAbort failure ->
            invalidOp (sprintf "scheduler cursor cannot be collected: %A" failure.reason)

    let private tryLoadOpen
        agent
        disposition
        storedTurn
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT turn_number, work_kind, work_identity, work_position, work_version, due_at, selected_at FROM scheduler_turns WHERE status = 'selected';"

        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let turn = reader.GetInt64(0)

            if turn <= 0L || turn > storedTurn then
                invalidOp "open scheduler turn is outside scheduler state"

            let dueAt =
                if reader.IsDBNull(5) then
                    None
                else
                    Some(reader.GetInt64(5))

            let candidate =
                storedCandidate
                    (ScheduledWorkKind.parse (reader.GetString(1)))
                    (reader.GetString(2))
                    (reader.GetInt64(3))
                    (reader.GetInt64(4))
                    dueAt

            let selectedAt = Instant(reader.GetInt64(6))

            if reader.Read() then
                invalidOp "scheduler has multiple open turns"

            Some(SchedulerClaim.create (Agent.id agent) turn candidate selectedAt disposition)

    let private openSelected dispatcher agent =
        protect None None (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (agent |> Agent.store)

            use transaction = connection.BeginTransaction(true)
            ensureCurrent dispatcher None None connection transaction
            let storedTurn, _ = loadCursor connection transaction

            let claim =
                tryLoadOpen agent SchedulerClaimDisposition.Existing storedTurn connection transaction

            transaction.Commit()
            Ok claim)

    let private materialize limits candidates =
        if List.length candidates > SchedulerLimits.maximumCandidates limits then
            Error(error None None SchedulerFailure.CandidateLimitExceeded)
        else
            let rec validate seen =
                function
                | [] -> Ok candidates
                | candidate :: tail ->
                    let key = SchedulerCandidate.kind candidate, SchedulerCandidate.identity candidate

                    if Set.contains key seen then
                        Error(error None (Some candidate) SchedulerFailure.DuplicateCandidate)
                    else
                        validate (Set.add key seen) tail

            validate Set.empty candidates

    let private candidateIsEligible now (connection: SqliteConnection) (transaction: SqliteTransaction) candidate =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT work_position, work_version, due_at, status, retry_at FROM scheduler_turns WHERE work_kind = @work_kind AND work_identity = @work_identity ORDER BY turn_number DESC LIMIT 1;"

        Rows.parameter command "@work_kind" (candidate |> SchedulerCandidate.kind |> ScheduledWorkKind.text)

        Rows.parameter command "@work_identity" (SchedulerCandidate.identity candidate)
        use reader = command.ExecuteReader()

        let prior =
            if reader.Read() then
                let dueAt =
                    if reader.IsDBNull(2) then
                        None
                    else
                        Some(reader.GetInt64(2))

                let retryAt =
                    if reader.IsDBNull(4) then
                        None
                    else
                        Some(reader.GetInt64(4))

                Some(reader.GetInt64(0), reader.GetInt64(1), dueAt, reader.GetString(3), retryAt)
            else
                None

        if reader.Read() then
            invalidOp "scheduler candidate history returned duplicate latest turns"

        reader.Close()

        let candidateDue = candidate |> SchedulerCandidate.dueAt |> optionalInstantValue

        let nowValue = instantValue now

        match prior with
        | Some(storedPosition, storedVersion, storedDue, _, _) when
            storedPosition <> SchedulerCandidate.position candidate
            || (storedVersion = SchedulerCandidate.version candidate
                && storedDue <> candidateDue)
            ->
            abort None (Some candidate) SchedulerFailure.CandidateConflict
        | Some(_, storedVersion, _, _, _) when SchedulerCandidate.version candidate < storedVersion ->
            abort None (Some candidate) SchedulerFailure.StaleCandidate
        | Some(_, storedVersion, _, "selected", _) when storedVersion = SchedulerCandidate.version candidate ->
            invalidOp "a selected scheduler turn was not reopened"
        | Some(_, storedVersion, _, "blocked", retryAt) when
            storedVersion = SchedulerCandidate.version candidate
            && (match retryAt with
                | None -> true
                | Some retry -> retry > nowValue)
            ->
            false
        | _ -> candidateDue |> Option.forall (fun dueAt -> dueAt <= nowValue)

    let private pruneAdvancedTurns connection transaction =
        Rows.execute
            connection
            transaction
            "DELETE FROM scheduler_turns WHERE status = 'advanced' AND NOT EXISTS (SELECT 1 FROM reminder_occurrences WHERE scheduler_turn_number = scheduler_turns.turn_number);"
            []
        |> ignore

    let private removePriorTurn connection transaction candidate =
        Rows.execute
            connection
            transaction
            "DELETE FROM scheduler_turns WHERE work_kind = @work_kind AND work_identity = @work_identity AND status <> 'selected' AND NOT EXISTS (SELECT 1 FROM reminder_occurrences WHERE scheduler_turn_number = scheduler_turns.turn_number);"
            [ "@work_kind", box (candidate |> SchedulerCandidate.kind |> ScheduledWorkKind.text)
              "@work_identity", box (SchedulerCandidate.identity candidate) ]
        |> ignore

    let private claimOwned limits dispatcher agent selectedAt candidates =
        match openSelected dispatcher agent with
        | Error failure -> Error failure
        | Ok(Some existing) -> Ok(Some existing)
        | Ok None ->
            match materialize limits candidates with
            | Error failure -> Error failure
            | Ok bounded ->
                protect None None (fun () ->
                    use connection =
                        Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

                    use transaction = connection.BeginTransaction(false)
                    ensureCurrent dispatcher None None connection transaction
                    let storedTurn, cursor = loadCursor connection transaction

                    match tryLoadOpen agent SchedulerClaimDisposition.Existing storedTurn connection transaction with
                    | Some existing ->
                        transaction.Commit()
                        Ok(Some existing)
                    | None ->
                        pruneAdvancedTurns connection transaction

                        let eligible =
                            bounded |> List.filter (candidateIsEligible selectedAt connection transaction)

                        match SchedulerSelection.choose cursor eligible with
                        | None ->
                            transaction.Commit()
                            Ok None
                        | Some(candidate, nextCursor) ->
                            if storedTurn = Int64.MaxValue then
                                abort None (Some candidate) SchedulerFailure.TurnExhausted

                            let turn = storedTurn + 1L
                            let kind = SchedulerCandidate.kind candidate

                            removePriorTurn connection transaction candidate

                            let dueAt =
                                candidate
                                |> SchedulerCandidate.dueAt
                                |> optionalInstantValue
                                |> Option.map box
                                |> Option.defaultValue (box DBNull.Value)

                            Rows.execute
                                connection
                                transaction
                                "INSERT INTO scheduler_turns(turn_number, work_kind, work_identity, work_position, work_version, due_at, selected_at, status, completed_at, blocker, blocker_utf8_bytes, retry_at) VALUES (@turn_number, @work_kind, @work_identity, @work_position, @work_version, @due_at, @selected_at, 'selected', NULL, NULL, NULL, NULL);"
                                [ "@turn_number", box turn
                                  "@work_kind", box (ScheduledWorkKind.text kind)
                                  "@work_identity", box (SchedulerCandidate.identity candidate)
                                  "@work_position", box (SchedulerCandidate.position candidate)
                                  "@work_version", box (SchedulerCandidate.version candidate)
                                  "@due_at", dueAt
                                  "@selected_at", box (instantValue selectedAt) ]
                            |> ignore

                            let stateUpdated =
                                Rows.execute
                                    connection
                                    transaction
                                    "UPDATE scheduler_state SET turn_number = @next_turn, last_kind = @last_kind WHERE singleton = 1 AND turn_number = @current_turn;"
                                    [ "@next_turn", box turn
                                      "@last_kind", box (ScheduledWorkKind.text kind)
                                      "@current_turn", box storedTurn ]

                            if stateUpdated <> 1 then
                                invalidOp "scheduler state changed during turn selection"

                            let nextKindCursor = Map.find kind nextCursor.byKind

                            let cursorUpdated =
                                Rows.execute
                                    connection
                                    transaction
                                    "UPDATE scheduler_cursors SET last_position = @last_position, last_identity = @last_identity, ceiling_position = @ceiling_position, ceiling_identity = @ceiling_identity WHERE work_kind = @work_kind;"
                                    [ "@last_position", box nextKindCursor.lastPosition
                                      "@last_identity", box nextKindCursor.lastIdentity
                                      "@ceiling_position", box nextKindCursor.ceilingPosition
                                      "@ceiling_identity", box nextKindCursor.ceilingIdentity
                                      "@work_kind", box (ScheduledWorkKind.text kind) ]

                            if cursorUpdated <> 1 then
                                invalidOp "scheduler cursor is missing during turn selection"

                            transaction.Commit()

                            Ok(
                                Some(
                                    SchedulerClaim.create
                                        (Agent.id agent)
                                        turn
                                        candidate
                                        selectedAt
                                        SchedulerClaimDisposition.Created
                                )
                            ))

    let claim limits dispatcher selectedAt candidates =
        withDispatcher dispatcher None None (fun agent -> claimOwned limits dispatcher agent selectedAt candidates)

    let private closeOwned dispatcher agent claim status completedAt blocker =
        let turn = SchedulerClaim.turnNumber claim
        let candidate = SchedulerClaim.candidate claim

        if SchedulerClaim.agent claim <> Agent.id agent then
            Error(error (Some turn) (Some candidate) SchedulerFailure.TurnMismatch)
        else
            protect (Some turn) (Some candidate) (fun () ->
                use connection =
                    Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

                use transaction = connection.BeginTransaction(false)
                ensureCurrent dispatcher (Some turn) (Some candidate) connection transaction
                use read = connection.CreateCommand()
                read.Transaction <- transaction

                read.CommandText <-
                    "SELECT status, blocker, retry_at FROM scheduler_turns WHERE turn_number = @turn_number AND work_kind = @work_kind AND work_identity = @work_identity AND work_position = @work_position AND work_version = @work_version;"

                Rows.parameter read "@turn_number" turn

                Rows.parameter read "@work_kind" (candidate |> SchedulerCandidate.kind |> ScheduledWorkKind.text)

                Rows.parameter read "@work_identity" (SchedulerCandidate.identity candidate)
                Rows.parameter read "@work_position" (SchedulerCandidate.position candidate)
                Rows.parameter read "@work_version" (SchedulerCandidate.version candidate)
                use reader = read.ExecuteReader()

                if not (reader.Read()) then
                    abort (Some turn) (Some candidate) SchedulerFailure.TurnMismatch

                let storedStatus = reader.GetString(0)

                let storedBlocker =
                    if reader.IsDBNull(1) then
                        None
                    else
                        Some(reader.GetString(1))

                let storedRetryAt =
                    if reader.IsDBNull(2) then
                        None
                    else
                        Some(reader.GetInt64(2))

                if reader.Read() then
                    invalidOp "scheduler turn identity has duplicate rows"

                reader.Close()

                let blockerReason, blockerBytes, retryAt =
                    match blocker with
                    | None -> box DBNull.Value, box DBNull.Value, box DBNull.Value
                    | Some value ->
                        let reason = value |> SchedulerBlocker.reason |> NonBlankText.text

                        box (ExactText.value reason),
                        box (ExactText.utf8ByteLength reason),
                        (value
                         |> SchedulerBlocker.retryAt
                         |> optionalInstantValue
                         |> Option.map box
                         |> Option.defaultValue (box DBNull.Value))

                let expectedBlocker =
                    blocker
                    |> Option.map (SchedulerBlocker.reason >> NonBlankText.text >> ExactText.value)

                let expectedRetryAt =
                    blocker |> Option.bind SchedulerBlocker.retryAt |> optionalInstantValue

                if String.Equals(storedStatus, status, StringComparison.Ordinal) then
                    if
                        String.Equals(status, "advanced", StringComparison.Ordinal)
                        || (storedBlocker = expectedBlocker && storedRetryAt = expectedRetryAt)
                    then
                        transaction.Commit()
                        Ok()
                    else
                        abort (Some turn) (Some candidate) SchedulerFailure.TurnMismatch
                elif not (String.Equals(storedStatus, "selected", StringComparison.Ordinal)) then
                    abort (Some turn) (Some candidate) SchedulerFailure.TurnMismatch
                else
                    let updated =
                        Rows.execute
                            connection
                            transaction
                            "UPDATE scheduler_turns SET status = @status, completed_at = @completed_at, blocker = @blocker, blocker_utf8_bytes = @blocker_utf8_bytes, retry_at = @retry_at WHERE turn_number = @turn_number AND status = 'selected';"
                            [ "@status", box status
                              "@completed_at", box (instantValue completedAt)
                              "@blocker", blockerReason
                              "@blocker_utf8_bytes", blockerBytes
                              "@retry_at", retryAt
                              "@turn_number", box turn ]

                    if updated <> 1 then
                        abort (Some turn) (Some candidate) SchedulerFailure.TurnMismatch

                    transaction.Commit()
                    Ok())

    let complete dispatcher claim completedAt =
        withDispatcher
            dispatcher
            (Some(SchedulerClaim.turnNumber claim))
            (Some(SchedulerClaim.candidate claim))
            (fun agent -> closeOwned dispatcher agent claim "advanced" completedAt None)

    let block dispatcher claim blockedAt blocker =
        withDispatcher
            dispatcher
            (Some(SchedulerClaim.turnNumber claim))
            (Some(SchedulerClaim.candidate claim))
            (fun agent ->
                match SchedulerBlocker.retryAt blocker with
                | Some retryAt when instantValue retryAt <= instantValue blockedAt ->
                    Error(
                        error
                            (Some(SchedulerClaim.turnNumber claim))
                            (Some(SchedulerClaim.candidate claim))
                            SchedulerFailure.InvalidRetryTime
                    )
                | _ -> closeOwned dispatcher agent claim "blocked" blockedAt (Some blocker))
