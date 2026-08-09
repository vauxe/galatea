namespace Galatea.Runtime

open System
open System.IO
open System.Text
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type UpstreamIdentityError =
    | Missing
    | TooLarge of maximumUtf8Bytes: int * observedAtLeastUtf8Bytes: int
    | InvalidUtf8

[<Struct>]
type UpstreamIdentity = private UpstreamIdentity of string

module UpstreamIdentity =

    [<Literal>]
    let maximumUtf8Bytes = 256

    let tryCreate (value: string) =
        if String.IsNullOrEmpty value then
            Error UpstreamIdentityError.Missing
        elif value.Length > maximumUtf8Bytes then
            Error(UpstreamIdentityError.TooLarge(maximumUtf8Bytes, value.Length))
        else
            try
                let actual = Utf8.byteCount value

                if actual > maximumUtf8Bytes then
                    Error(UpstreamIdentityError.TooLarge(maximumUtf8Bytes, actual))
                else
                    Ok(UpstreamIdentity value)
            with :? EncoderFallbackException ->
                Error UpstreamIdentityError.InvalidUtf8

    let toText (UpstreamIdentity value) = value

[<RequireQualifiedAccess>]
type AdmissionLimitsError =
    | InvalidContent of ContentValidationError
    | InvalidPendingEventLimit
    | InvalidActiveThreadLimit
    | InvalidCapacity
    | InvalidRecoveryReserve

type AdmissionLimits =
    private
        { contentValue: ContentLimits
          maximumPendingEventsValue: int
          maximumActiveThreadsValue: int
          totalCapacityUnitsValue: int64
          recoveryReserveUnitsValue: int64 }

module AdmissionLimits =

    let tryCreate content maximumPendingEvents maximumActiveThreads totalCapacityUnits recoveryReserveUnits =
        match AgentContent.validate content [] with
        | Error failure -> Error(AdmissionLimitsError.InvalidContent failure)
        | Ok() when maximumPendingEvents < 0 -> Error AdmissionLimitsError.InvalidPendingEventLimit
        | Ok() when maximumActiveThreads <= 0 -> Error AdmissionLimitsError.InvalidActiveThreadLimit
        | Ok() when totalCapacityUnits < 0L -> Error AdmissionLimitsError.InvalidCapacity
        | Ok() when recoveryReserveUnits < 0L || recoveryReserveUnits > totalCapacityUnits ->
            Error AdmissionLimitsError.InvalidRecoveryReserve
        | Ok() ->
            Ok
                { contentValue = content
                  maximumPendingEventsValue = maximumPendingEvents
                  maximumActiveThreadsValue = maximumActiveThreads
                  totalCapacityUnitsValue = totalCapacityUnits
                  recoveryReserveUnitsValue = recoveryReserveUnits }

    let internal content limits = limits.contentValue
    let internal maximumPendingEvents limits = limits.maximumPendingEventsValue
    let internal maximumActiveThreads limits = limits.maximumActiveThreadsValue
    let totalCapacityUnits limits = limits.totalCapacityUnitsValue
    let recoveryReserveUnits limits = limits.recoveryReserveUnitsValue

type EventOccurrence =
    { upstreamIdentity: UpstreamIdentity
      thread: ThreadId
      source: EventSource
      kind: EventKind
      content: AgentContent list
      admittedAt: Instant }

[<RequireQualifiedAccess>]
type AdmissionDisposition =
    | Created
    | Existing

type AdmissionResult = private AdmissionResult of AgentEvent * AdmissionDisposition

module AdmissionResult =
    let event (AdmissionResult(event, _)) = event
    let disposition (AdmissionResult(_, disposition)) = disposition

    let internal create event disposition = AdmissionResult(event, disposition)

[<RequireQualifiedAccess>]
type AdmissionFailure =
    | InvalidContent of ContentValidationError
    | MissingThread
    | InvalidContentReference of ContentFailure
    | Conflict
    | ActiveThreadCapacityExhausted
    | PendingCapacityExhausted
    | StorageCapacityExhausted
    | CorruptStore of message: string
    | StorageFailure of message: string

type AdmissionError =
    { eventId: EventId option
      reason: AdmissionFailure }

module Admission =

    let private error eventId reason =
        Error { eventId = eventId; reason = reason }

    let private principalFields source =
        match EventSource.authenticatedPrincipal source with
        | None -> "", box DBNull.Value, box DBNull.Value
        | Some principal ->
            AuthenticatedPrincipal.identity principal,
            box (AuthenticatedPrincipal.identity principal),
            box (AuthenticatedPrincipal.assurance principal)

    let private eventCapacity eventId occurrence replyDestination =
        let mutable units = 1L
        let mutable overflowed = false

        let add amount =
            if amount < 0L || units > Int64.MaxValue - amount then
                overflowed <- true
            else
                units <- units + amount

        let addText value = add (int64 (Utf8.byteCount value))

        addText (EventId.toText eventId)
        addText (ThreadId.toText occurrence.thread)
        addText (EventSource.adapter occurrence.source)
        addText (EventSource.channel occurrence.source)
        addText (UpstreamIdentity.toText occurrence.upstreamIdentity)
        add 16L

        match EventSource.authenticatedPrincipal occurrence.source with
        | Some principal ->
            addText (AuthenticatedPrincipal.identity principal)
            addText (AuthenticatedPrincipal.assurance principal)
        | None -> ()

        addText (EventSource.adapter replyDestination)
        addText (EventSource.channel replyDestination)

        match EventSource.authenticatedPrincipal replyDestination with
        | Some principal ->
            addText (AuthenticatedPrincipal.identity principal)
            addText (AuthenticatedPrincipal.assurance principal)
        | None -> ()

        for part in occurrence.content do
            add 1L

            match part with
            | AgentContent.Text text -> add (ExactText.utf8ByteLength text)
            | AgentContent.Media reference
            | AgentContent.Reference reference ->
                add (ExactContentRef.byteLength reference)
                addText (ContentDigest.toText (ExactContentRef.digest reference))
                addText (ExactContentRef.mediaType reference)

                match ExactContentRef.preview reference with
                | Some preview -> add (ExactText.utf8ByteLength preview)
                | None -> ()

        units, overflowed

    let private validateReferences limits agent connection transaction content =
        let rec validate =
            function
            | [] -> Ok()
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
                | Error failure -> Error failure.reason
                | Ok _ -> validate tail

        validate content

    let private existingAdmission
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (occurrence: EventOccurrence)
        replyDestination
        payloadDigest
        contentId
        (event: AgentEvent)
        =
        let principalScope, _, _ = principalFields occurrence.source
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT a.payload_digest, a.event_id, e.thread_id, e.source_adapter, e.source_channel, e.source_principal, e.source_assurance, e.reply_adapter, e.reply_channel, e.reply_principal, e.reply_assurance, e.kind, e.content_id FROM admissions a JOIN events e ON e.event_id = a.event_id WHERE a.source_adapter = @source_adapter AND a.source_channel = @source_channel AND a.principal_scope = @principal_scope AND a.upstream_identity = @upstream_identity;"

        Rows.parameter command "@source_adapter" (EventSource.adapter occurrence.source)
        Rows.parameter command "@source_channel" (EventSource.channel occurrence.source)
        Rows.parameter command "@principal_scope" principalScope
        Rows.parameter command "@upstream_identity" (UpstreamIdentity.toText occurrence.upstreamIdentity)
        use reader = command.ExecuteReader()

        if reader.Read() then
            let storedPayload = reader.GetString(0)
            let storedEventId = reader.GetString(1)
            let storedThread = reader.GetString(2)
            let storedAdapter = reader.GetString(3)
            let storedChannel = reader.GetString(4)

            let storedPrincipal =
                if reader.IsDBNull(5) then
                    None
                else
                    Some(reader.GetString(5))

            let storedAssurance =
                if reader.IsDBNull(6) then
                    None
                else
                    Some(reader.GetString(6))

            let storedReplyAdapter = reader.GetString(7)
            let storedReplyChannel = reader.GetString(8)

            let storedReplyPrincipal =
                if reader.IsDBNull(9) then
                    None
                else
                    Some(reader.GetString(9))

            let storedReplyAssurance =
                if reader.IsDBNull(10) then
                    None
                else
                    Some(reader.GetString(10))

            let storedKind = reader.GetString(11)
            let storedContentId = reader.GetString(12)

            let expectedPrincipal, expectedAssurance =
                match EventSource.authenticatedPrincipal occurrence.source with
                | None -> None, None
                | Some principal ->
                    Some(AuthenticatedPrincipal.identity principal), Some(AuthenticatedPrincipal.assurance principal)

            let expectedReplyPrincipal, expectedReplyAssurance =
                match EventSource.authenticatedPrincipal replyDestination with
                | None -> None, None
                | Some principal ->
                    Some(AuthenticatedPrincipal.identity principal), Some(AuthenticatedPrincipal.assurance principal)

            if reader.Read() then
                invalidOp "a deduplication key has multiple admissions"

            if
                String.Equals(storedPayload, payloadDigest, StringComparison.Ordinal)
                && String.Equals(storedEventId, EventId.toText (AgentEvent.id event), StringComparison.Ordinal)
            then
                if
                    not (String.Equals(storedThread, ThreadId.toText occurrence.thread, StringComparison.Ordinal))
                    || not (
                        String.Equals(storedAdapter, EventSource.adapter occurrence.source, StringComparison.Ordinal)
                    )
                    || not (
                        String.Equals(storedChannel, EventSource.channel occurrence.source, StringComparison.Ordinal)
                    )
                    || storedPrincipal <> expectedPrincipal
                    || storedAssurance <> expectedAssurance
                    || not (
                        String.Equals(
                            storedReplyAdapter,
                            EventSource.adapter replyDestination,
                            StringComparison.Ordinal
                        )
                    )
                    || not (
                        String.Equals(
                            storedReplyChannel,
                            EventSource.channel replyDestination,
                            StringComparison.Ordinal
                        )
                    )
                    || storedReplyPrincipal <> expectedReplyPrincipal
                    || storedReplyAssurance <> expectedReplyAssurance
                    || not (
                        String.Equals(storedKind, Canonical.eventKindText occurrence.kind, StringComparison.Ordinal)
                    )
                    || not (String.Equals(storedContentId, contentId, StringComparison.Ordinal))
                then
                    invalidOp "a durable admission does not match its event"
                else
                    Some(Ok(AdmissionResult.create event AdmissionDisposition.Existing))
            else
                Some(error (Some(AgentEvent.id event)) AdmissionFailure.Conflict)
        else
            None

    let private insertEvent connection transaction occurrence replyDestination contentId event capacityUnits =
        let principalScope, principal, assurance = principalFields occurrence.source
        let _, replyPrincipal, replyAssurance = principalFields replyDestination

        let currentPosition =
            Rows.scalarInt64 connection transaction "SELECT COALESCE(MAX(admission_position), 0) FROM events;" []

        if currentPosition = Int64.MaxValue then
            invalidOp "event admission position is exhausted"

        Rows.execute
            connection
            transaction
            "INSERT INTO events(admission_position, event_id, thread_id, source_adapter, source_channel, source_principal, source_assurance, reply_adapter, reply_channel, reply_principal, reply_assurance, kind, content_id, admitted_at, capacity_units, status, accepted_event_position, accepted_history_position) VALUES (@admission_position, @event_id, @thread_id, @source_adapter, @source_channel, @source_principal, @source_assurance, @reply_adapter, @reply_channel, @reply_principal, @reply_assurance, @kind, @content_id, @admitted_at, @capacity_units, 'pending', NULL, NULL);"
            [ "@admission_position", box (currentPosition + 1L)
              "@event_id", box (EventId.toText (AgentEvent.id event))
              "@thread_id", box (ThreadId.toText occurrence.thread)
              "@source_adapter", box (EventSource.adapter occurrence.source)
              "@source_channel", box (EventSource.channel occurrence.source)
              "@source_principal", principal
              "@source_assurance", assurance
              "@reply_adapter", box (EventSource.adapter replyDestination)
              "@reply_channel", box (EventSource.channel replyDestination)
              "@reply_principal", replyPrincipal
              "@reply_assurance", replyAssurance
              "@kind", box (Canonical.eventKindText occurrence.kind)
              "@content_id", box contentId
              "@admitted_at", box (let (Instant value) = occurrence.admittedAt in value)
              "@capacity_units", box capacityUnits ]
        |> ignore

        principalScope

    let private insertAdmission connection transaction occurrence payloadDigest event principalScope =
        Rows.execute
            connection
            transaction
            "INSERT INTO admissions(source_adapter, source_channel, principal_scope, upstream_identity, payload_digest, event_id) VALUES (@source_adapter, @source_channel, @principal_scope, @upstream_identity, @payload_digest, @event_id);"
            [ "@source_adapter", box (EventSource.adapter occurrence.source)
              "@source_channel", box (EventSource.channel occurrence.source)
              "@principal_scope", box principalScope
              "@upstream_identity", box (UpstreamIdentity.toText occurrence.upstreamIdentity)
              "@payload_digest", box payloadDigest
              "@event_id", box (EventId.toText (AgentEvent.id event)) ]
        |> ignore

    let private prepare limits agent occurrence replyDestination =
        let contentLimits = AdmissionLimits.content limits

        match AgentContent.validate contentLimits occurrence.content with
        | Error failure -> error None (AdmissionFailure.InvalidContent failure)
        | Ok() ->
            let contentId = Canonical.contentId occurrence.content

            let payloadDigest =
                Canonical.payloadDigest occurrence.thread occurrence.source replyDestination occurrence.kind contentId

            let eventId =
                EventId.derive
                    [ AgentId.toText (Agent.id agent)
                      Canonical.scopeDigest
                          (Agent.id agent)
                          occurrence.source
                          (UpstreamIdentity.toText occurrence.upstreamIdentity) ]
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "could not derive event identity: %A" failure))

            let event =
                AgentEvent.tryAdmit
                    contentLimits
                    eventId
                    occurrence.thread
                    occurrence.source
                    occurrence.kind
                    occurrence.content
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "validated event was rejected: %A" failure))

            Ok(contentLimits, contentId, payloadDigest, eventId, event)

    let private admitPrepared
        limits
        agent
        occurrence
        replyDestination
        contentLimits
        contentId
        payloadDigest
        eventId
        event
        connection
        transaction
        =
        match existingAdmission connection transaction occurrence replyDestination payloadDigest contentId event with
        | Some result -> result
        | None ->
            let threadExists =
                (Rows.scalarInt64
                    connection
                    transaction
                    "SELECT EXISTS(SELECT 1 FROM threads WHERE thread_id = @thread_id AND agent_id = @agent_id);"
                    [ "@thread_id", box (ThreadId.toText occurrence.thread)
                      "@agent_id", box (AgentId.toText (Agent.id agent)) ]) = 1L

            if not threadExists then
                error (Some eventId) AdmissionFailure.MissingThread
            else
                let otherCapacityConsumers =
                    ThreadActivity.countExcluding connection transaction occurrence.thread

                if otherCapacityConsumers >= int64 (AdmissionLimits.maximumActiveThreads limits) then
                    error (Some eventId) AdmissionFailure.ActiveThreadCapacityExhausted
                else
                    let pending =
                        Rows.scalarInt64
                            connection
                            transaction
                            "SELECT COUNT(*) FROM events WHERE status = 'pending';"
                            []

                    if pending >= int64 (AdmissionLimits.maximumPendingEvents limits) then
                        error (Some eventId) AdmissionFailure.PendingCapacityExhausted
                    else
                        match validateReferences contentLimits agent connection transaction occurrence.content with
                        | Error failure -> error (Some eventId) (AdmissionFailure.InvalidContentReference failure)
                        | Ok() ->
                            let capacityUnits, capacityOverflowed =
                                eventCapacity eventId occurrence replyDestination

                            let used =
                                Rows.scalarInt64
                                    connection
                                    transaction
                                    "SELECT ordinary_admission_units + retained_record_units + open_reserve_units + protected_reserve_units FROM resource_usage WHERE singleton = 1;"
                                    []

                            let available =
                                AdmissionLimits.totalCapacityUnits limits
                                - AdmissionLimits.recoveryReserveUnits limits

                            if
                                capacityOverflowed
                                || capacityUnits > available
                                || used > available - capacityUnits
                            then
                                error (Some eventId) AdmissionFailure.StorageCapacityExhausted
                            else
                                Rows.insertContent connection transaction contentLimits contentId occurrence.content

                                let principalScope =
                                    insertEvent
                                        connection
                                        transaction
                                        occurrence
                                        replyDestination
                                        contentId
                                        event
                                        capacityUnits

                                insertAdmission connection transaction occurrence payloadDigest event principalScope

                                let updated =
                                    Rows.execute
                                        connection
                                        transaction
                                        "UPDATE resource_usage SET ordinary_admission_units = ordinary_admission_units + @capacity_units WHERE singleton = 1;"
                                        [ "@capacity_units", box capacityUnits ]

                                if updated <> 1 then
                                    invalidOp "agent store is missing resource usage"

                                Ok(AdmissionResult.create event AdmissionDisposition.Created)

    let internal admitInTransactionWithReplyDestination
        limits
        agent
        connection
        transaction
        occurrence
        replyDestination
        =
        match prepare limits agent occurrence replyDestination with
        | Error failure -> Error failure
        | Ok(contentLimits, contentId, payloadDigest, eventId, event) ->
            admitPrepared
                limits
                agent
                occurrence
                replyDestination
                contentLimits
                contentId
                payloadDigest
                eventId
                event
                connection
                transaction

    let internal admitInTransaction limits agent connection transaction occurrence =
        admitInTransactionWithReplyDestination limits agent connection transaction occurrence occurrence.source

    let admit limits agent occurrence =
        let replyDestination = occurrence.source

        match prepare limits agent occurrence replyDestination with
        | Error failure -> Error failure
        | Ok(contentLimits, contentId, payloadDigest, eventId, event) ->

            try
                use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                use transaction = connection.BeginTransaction(false)

                let result =
                    admitPrepared
                        limits
                        agent
                        occurrence
                        replyDestination
                        contentLimits
                        contentId
                        payloadDigest
                        eventId
                        event
                        connection
                        transaction

                match result with
                | Ok _ ->
                    transaction.Commit()
                    result
                | Error _ -> result
            with
            | :? InvalidOperationException as failure ->
                error (Some eventId) (AdmissionFailure.CorruptStore failure.Message)
            | :? SqliteException as failure -> error (Some eventId) (AdmissionFailure.StorageFailure failure.Message)
            | :? IOException as failure -> error (Some eventId) (AdmissionFailure.StorageFailure failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error (Some eventId) (AdmissionFailure.StorageFailure failure.Message)
