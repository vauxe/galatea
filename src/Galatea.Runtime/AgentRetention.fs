namespace Galatea.Runtime

open System
open System.IO
open System.Text
open Galatea.Core
open Microsoft.Data.Sqlite

type RetentionLimits =
    { maximumHistoryBytes: int64 option
      maximumRowsPerPass: int
      maximumScannedRows: int
      maximumContentObjectsPerPass: int
      maximumOrphanFilesPerPass: int }

type RetentionReport =
    { eventsRetired: int
      operationsRetired: int
      contentObjectsCollected: int
      orphanFilesCollected: int
      historyBudgetSatisfied: bool
      contentScanComplete: bool
      fileCleanupComplete: bool }

[<RequireQualifiedAccess>]
type AgentRetentionFailure =
    | InvalidLimits
    | Store of AgentStoreError

module AgentRetention =

    [<RequireQualifiedAccess>]
    type private DetailKind =
        | Event
        | Operation

    type private DetailReference =
        { kind: DetailKind
          id: string
          byteLength: int64 }

    type private DatabaseReport =
        { eventsRetired: int
          operationsRetired: int
          collectedDigests: string list
          historyBudgetSatisfied: bool
          contentScanComplete: bool }

    let private validLimits limits =
        limits.maximumHistoryBytes |> Option.forall (fun value -> value >= 0L)
        && limits.maximumRowsPerPass > 0
        && limits.maximumScannedRows >= limits.maximumRowsPerPass
        && limits.maximumContentObjectsPerPass > 0
        && limits.maximumOrphanFilesPerPass > 0

    let private parameter (command: SqliteCommand) name value =
        command.Parameters.AddWithValue(name, value) |> ignore

    let private execute (connection: SqliteConnection) (transaction: SqliteTransaction) sql parameters =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            parameter command name value

        command.ExecuteNonQuery()

    let private readState (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- RowCodec.selectSql<StateRow> "state" + " WHERE id = 'current';"
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "the current state is missing"

        let row = RowCodec.read<StateRow> reader

        if reader.Read() then
            invalidOp "the current state is duplicated"

        row

    let private evidenceDependencies state =
        state
        |> AgentState.views
        |> CurrentViews.memories
        |> List.collect (fun memory -> memory |> Memory.body |> MemoryBody.evidence |> Evidence.references)
        |> List.fold
            (fun (events, history) reference ->
                match reference with
                | EvidenceRef.Event id -> Set.add (EventId.toText id) events, history
                | EvidenceRef.History id -> events, Set.add (HistoryId.toText id) history
                | EvidenceRef.Content _ -> events, history)
            (Set.empty, Set.empty)

    let private readOperationProtection (connection: SqliteConnection) (transaction: SqliteTransaction) id =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            """
            SELECT o.event_id, parent.operation_id FROM operations o
            LEFT JOIN attempts parent ON parent.id = o.parent_attempt_id
            WHERE o.id = @id;
            """

        parameter command "@id" id
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp ("protected operation is missing: " + id)

        let eventId = reader.GetString 0
        let parent = if reader.IsDBNull 1 then None else Some(reader.GetString 1)

        if reader.Read() then
            invalidOp "protected operation identity is duplicated"

        eventId, parent

    let private activeOperations maximum (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT id FROM operations WHERE state <> 'settled' ORDER BY position LIMIT @limit;"
        parameter command "@limit" (int64 maximum + 1L)
        use reader = command.ExecuteReader()
        let ids = ResizeArray<string>()

        while reader.Read() do
            ids.Add(reader.GetString 0)

        if ids.Count > maximum then
            invalidOp "active operation protection exceeds the retention scan limit"

        List.ofSeq ids

    let private expandProtection
        maximum
        explicitOperations
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        =
        let seeds = activeOperations maximum connection transaction @ explicitOperations

        let rec expand pending operations events =
            match pending with
            | [] -> operations, events
            | id :: rest when Set.contains id operations -> expand rest operations events
            | _ when operations.Count >= maximum ->
                invalidOp "operation protection ancestry exceeds the retention scan limit"
            | id :: rest ->
                let eventId, parent = readOperationProtection connection transaction id

                expand
                    (parent |> Option.map (fun value -> value :: rest) |> Option.defaultValue rest)
                    (Set.add id operations)
                    (Set.add eventId events)

        expand seeds Set.empty Set.empty

    let private historyIdentity reference =
        match reference.kind with
        | DetailKind.Event -> EventId.tryParse reference.id |> Result.map HistoryId.ofEvent
        | DetailKind.Operation -> OperationId.tryParse reference.id |> Result.map HistoryId.ofOperation
        |> Result.map HistoryId.toText
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid retained history identity: %A" failure))

    let private candidates maximum (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            """
            SELECT category, id, byte_length FROM (
                SELECT 'event' AS category, e.id, e.position, length(e.payload) AS byte_length
                FROM events e WHERE e.payload IS NOT NULL
                UNION ALL
                SELECT 'operation', o.id, o.position, length(o.payload)
                FROM operations o WHERE o.payload IS NOT NULL AND o.state = 'settled'
            ) ORDER BY position, category, id LIMIT @limit;
            """

        parameter command "@limit" maximum
        use reader = command.ExecuteReader()
        let values = ResizeArray<DetailReference>()

        while reader.Read() do
            let kind =
                match reader.GetString 0 with
                | "event" -> DetailKind.Event
                | "operation" -> DetailKind.Operation
                | value -> invalidOp ("invalid detail category " + value)

            values.Add
                { kind = kind
                  id = reader.GetString 1
                  byteLength = reader.GetInt64 2 }

        List.ofSeq values

    let private retainedHistoryBytes (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            """
            SELECT COALESCE((SELECT SUM(length(payload)) FROM events WHERE payload IS NOT NULL), 0)
                 + COALESCE((SELECT SUM(length(payload)) FROM operations WHERE payload IS NOT NULL), 0);
            """

        Convert.ToInt64(command.ExecuteScalar())

    let private retireDetails
        limits
        protectedOperations
        protectedEvents
        evidenceEvents
        evidenceHistory
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        =
        let totalBytes = retainedHistoryBytes connection transaction

        let required =
            limits.maximumHistoryBytes
            |> Option.map (fun maximum -> max 0L (totalBytes - maximum))
            |> Option.defaultValue 0L

        if required = 0L then
            0, 0, true
        else
            let mutable reclaimed = 0L
            let mutable events = 0
            let mutable operations = 0

            let eligible reference =
                not (Set.contains (historyIdentity reference) evidenceHistory)
                && match reference.kind with
                   | DetailKind.Event ->
                       not (Set.contains reference.id protectedEvents)
                       && not (Set.contains reference.id evidenceEvents)
                   | DetailKind.Operation -> not (Set.contains reference.id protectedOperations)

            let rec select count planned selected =
                function
                | [] -> List.rev selected
                | _ when count = limits.maximumRowsPerPass || planned >= required -> List.rev selected
                | reference :: rest when eligible reference ->
                    select (count + 1) (planned + reference.byteLength) (reference :: selected) rest
                | _ :: rest -> select count planned selected rest

            let selected =
                candidates limits.maximumScannedRows connection transaction |> select 0 0L []

            for reference in selected do
                let table =
                    match reference.kind with
                    | DetailKind.Event ->
                        events <- events + 1
                        "events"
                    | DetailKind.Operation ->
                        operations <- operations + 1
                        "operations"

                let changed =
                    execute
                        connection
                        transaction
                        $"UPDATE %s{table} SET payload = NULL WHERE id = @id AND payload IS NOT NULL;"
                        [ "@id", box reference.id ]

                if changed <> 1 then
                    invalidOp "selected retention detail changed before retirement"

                reclaimed <- reclaimed + reference.byteLength

            events, operations, reclaimed >= required

    let private isLowerHex value =
        value >= byte '0' && value <= byte '9' || value >= byte 'a' && value <= byte 'f'

    let private findDigests (bytes: byte[]) (digests: Collections.Generic.HashSet<string>) =
        if bytes.Length >= 64 then
            let mutable offset = 0

            while offset <= bytes.Length - 64 do
                let mutable index = 0

                while index < 64 && isLowerHex bytes[offset + index] do
                    index <- index + 1

                if index = 64 then
                    digests.Add(Encoding.ASCII.GetString(bytes, offset, 64)) |> ignore
                    offset <- offset + 64
                else
                    offset <- offset + max 1 (index + 1)

    [<Literal>]
    let private retainedPayloads =
        """
        SELECT bytes FROM (
            SELECT payload AS bytes FROM state
            UNION ALL SELECT payload FROM threads
            UNION ALL SELECT source FROM events
            UNION ALL SELECT payload FROM events WHERE payload IS NOT NULL
            UNION ALL SELECT payload FROM operations WHERE payload IS NOT NULL
            UNION ALL SELECT problem FROM operations WHERE problem IS NOT NULL
            UNION ALL SELECT outcome FROM attempts WHERE outcome IS NOT NULL
            UNION ALL SELECT model_request FROM attempts WHERE model_request IS NOT NULL
            UNION ALL SELECT decision FROM attempts WHERE decision IS NOT NULL
            UNION ALL SELECT decision_outcome FROM attempts WHERE decision_outcome IS NOT NULL
        )
        """

    let private scanRetainedDigests maximum (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use count = connection.CreateCommand()
        count.Transaction <- transaction
        count.CommandText <- $"SELECT COUNT(*) FROM (%s{retainedPayloads});"
        let total = count.ExecuteScalar() |> Convert.ToInt64

        if total > int64 maximum then
            None
        else
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- retainedPayloads + ";"
            use reader = command.ExecuteReader()
            let referenced = Collections.Generic.HashSet<string>(StringComparer.Ordinal)

            while reader.Read() do
                findDigests (reader.GetFieldValue<byte[]> 0) referenced

            Some referenced

    let private collectContent limits (connection: SqliteConnection) (transaction: SqliteTransaction) =
        match scanRetainedDigests limits.maximumScannedRows connection transaction with
        | None -> [], false
        | Some referenced ->
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <- "SELECT digest FROM content_objects ORDER BY position LIMIT @limit;"
            parameter command "@limit" (int64 limits.maximumScannedRows + 1L)
            use reader = command.ExecuteReader()
            let scanned = ResizeArray<string>()

            while reader.Read() do
                scanned.Add(reader.GetString 0)

            reader.Close()

            let candidates = scanned |> Seq.filter (referenced.Contains >> not) |> List.ofSeq

            let selected = candidates |> List.truncate limits.maximumContentObjectsPerPass

            for digest in selected do
                let changed =
                    execute
                        connection
                        transaction
                        "DELETE FROM content_objects WHERE digest = @digest;"
                        [ "@digest", box digest ]

                if changed <> 1 then
                    invalidOp "selected content object changed before collection"

            selected,
            scanned.Count <= limits.maximumScannedRows
            && candidates.Length <= limits.maximumContentObjectsPerPass

    let private databasePass limits explicitOperations store =
        AgentStore.writeTransaction store (fun connection transaction ->
            let stateRow = readState connection transaction

            let state =
                Codec.decode<AgentState> stateRow.payload
                |> Result.defaultWith (fun failure -> invalidOp ("invalid current state: " + failure))

            let evidenceEvents, evidenceHistory = evidenceDependencies state

            let protectedOperations, protectedEvents =
                expandProtection limits.maximumScannedRows explicitOperations connection transaction

            let events, operations, historyComplete =
                retireDetails
                    limits
                    protectedOperations
                    protectedEvents
                    evidenceEvents
                    evidenceHistory
                    connection
                    transaction

            let collected, contentComplete = collectContent limits connection transaction

            Ok
                { eventsRetired = events
                  operationsRetired = operations
                  collectedDigests = collected
                  historyBudgetSatisfied = historyComplete
                  contentScanComplete = contentComplete })

    let private tryDelete path =
        try
            if File.Exists path then
                File.Delete path

            true
        with
        | :? IOException
        | :? UnauthorizedAccessException -> false

    let private isStagingName (name: string) =
        if name.Length <> 98 || name[0] <> '.' || name[65] <> '.' then
            false
        else
            let digest = name.Substring(1, 64)
            let nonce = name.Substring(66, 32)

            ContentDigest.tryParse digest |> Result.isOk
            && (nonce |> Seq.forall Char.IsAsciiHexDigit)

    let private fileName (path: string) =
        Path.GetFileName path
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp ("path has no file name: " + path))

    let private collectFiles limits collectedDigests store =
        let directory = AgentContentStore.contentDirectory store
        let mutable cleanupComplete = true
        let mutable orphans = 0

        for digest in collectedDigests do
            match ContentDigest.tryParse digest with
            | Error _ -> cleanupComplete <- false
            | Ok value ->
                if not (tryDelete (AgentContentStore.absolutePath store value)) then
                    cleanupComplete <- false

        if Directory.Exists directory then
            try
                let mutable scanned = 0
                let mutable hasMore = false

                for path in Directory.EnumerateFiles directory do
                    if
                        scanned < limits.maximumScannedRows
                        && orphans < limits.maximumOrphanFilesPerPass
                    then
                        scanned <- scanned + 1
                        let name = fileName path

                        match ContentDigest.tryParse name with
                        | Ok digest ->
                            match AgentStore.readContentObject store (ContentDigest.toText digest) with
                            | Ok None ->
                                if tryDelete path then
                                    orphans <- orphans + 1
                                else
                                    cleanupComplete <- false
                            | Ok(Some _) -> ()
                            | Error _ -> cleanupComplete <- false
                        | Error _ when isStagingName name ->
                            if tryDelete path then
                                orphans <- orphans + 1
                            else
                                cleanupComplete <- false
                        | Error _ -> ()
                    else
                        hasMore <- true

                if hasMore then
                    cleanupComplete <- false
            with
            | :? IOException
            | :? UnauthorizedAccessException -> cleanupComplete <- false

        orphans, cleanupComplete

    let compact limits protectedOperationIds store =
        if not (validLimits limits) then
            Error AgentRetentionFailure.InvalidLimits
        else
            let protectedOperations = Set.ofList protectedOperationIds

            if protectedOperations.Count > limits.maximumScannedRows then
                Error AgentRetentionFailure.InvalidLimits
            else
                AgentStore.withContentLock store (fun () ->
                    databasePass limits (Set.toList protectedOperations) store
                    |> Result.mapError AgentRetentionFailure.Store
                    |> Result.map (fun database ->
                        let orphans, filesComplete = collectFiles limits database.collectedDigests store

                        { eventsRetired = database.eventsRetired
                          operationsRetired = database.operationsRetired
                          contentObjectsCollected = database.collectedDigests.Length
                          orphanFilesCollected = orphans
                          historyBudgetSatisfied = database.historyBudgetSatisfied
                          contentScanComplete = database.contentScanComplete
                          fileCleanupComplete = filesComplete }))
