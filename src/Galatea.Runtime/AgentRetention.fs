namespace Galatea.Runtime

open System
open System.IO
open System.Text
open Galatea.Core
open Microsoft.Data.Sqlite

type RetentionLimits =
    { retainedPositions: int64
      maximumRowsPerPass: int
      maximumScannedRows: int
      maximumContentObjectsPerPass: int
      maximumOrphanFilesPerPass: int }

type RetentionReport =
    { eventsRetired: int
      operationsRetired: int
      observationsRetired: int
      contentObjectsCollected: int
      orphanFilesCollected: int
      detailScanComplete: bool
      contentScanComplete: bool
      fileCleanupComplete: bool }

[<RequireQualifiedAccess>]
type AgentRetentionFailure =
    | InvalidLimits
    | Store of AgentStoreError

module AgentRetention =

    type private DetailReference =
        { category: string
          id: string
          position: int64 }

    type private DatabaseReport =
        { eventsRetired: int
          operationsRetired: int
          observationsRetired: int
          collectedDigests: string list
          detailScanComplete: bool
          contentScanComplete: bool }

    let private validLimits limits =
        limits.retainedPositions > 0L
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

    let private evidenceDependencies state =
        let references =
            [ yield!
                  state
                  |> AgentState.views
                  |> CurrentViews.goals
                  |> List.choose (fun goal ->
                      match Goal.status goal with
                      | GoalStatus.Completed(_, evidence) -> Some evidence
                      | GoalStatus.Active
                      | GoalStatus.Deferred _
                      | GoalStatus.Retired _ -> None)
                  |> List.collect Evidence.references

              yield!
                  state
                  |> AgentState.views
                  |> CurrentViews.memories
                  |> List.collect (fun memory -> memory |> Memory.body |> MemoryBody.evidence |> Evidence.references) ]

        references
        |> List.fold
            (fun (events, history) reference ->
                match reference with
                | EvidenceRef.Event id -> Set.add (EventId.toText id) events, history
                | EvidenceRef.History id -> events, Set.add (HistoryId.toText id) history
                | EvidenceRef.Content _ -> events, history)
            (Set.empty, Set.empty)

    let private historyId category identity =
        (match category with
         | "event" -> EventId.tryParse identity |> Result.map HistoryId.ofEvent
         | "operation" -> OperationId.tryParse identity |> Result.map HistoryId.ofOperation
         | "observation" -> EventId.tryParse identity |> Result.map HistoryId.ofObservation
         | _ -> Error IdentityError.InvalidFormat)
        |> Result.map HistoryId.toText
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid retained history identity: %A" failure))

    let private expandProtectedOperations
        maximum
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        protectedOperations
        =
        let rec expand scanned pending retained =
            match pending with
            | [] -> retained
            | _ when scanned >= maximum -> invalidOp "protected operation ancestry exceeds the retention scan limit"
            | id :: tail when Set.contains id retained -> expand scanned tail retained
            | id :: tail ->
                use command = connection.CreateCommand()
                command.Transaction <- transaction
                command.CommandText <- "SELECT parent_id FROM operations WHERE id = @id;"
                parameter command "@id" id

                use reader = command.ExecuteReader()

                let parent =
                    if not (reader.Read()) then None
                    elif reader.IsDBNull 0 then None
                    else Some(reader.GetString 0)

                if reader.Read() then
                    invalidOp "protected operation identity is duplicated"

                expand
                    (scanned + 1)
                    (parent |> Option.map (fun value -> value :: tail) |> Option.defaultValue tail)
                    (Set.add id retained)

        expand 0 (Set.toList protectedOperations) Set.empty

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

    let private detailReferences maximum cutoff (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT category, id, position FROM ("
            + "SELECT 'event' AS category, e.id, e.position FROM events e WHERE e.detail_available = 1 AND e.state = 'settled' AND e.position < @cutoff AND NOT EXISTS (SELECT 1 FROM operations o WHERE o.event_id = e.id AND o.state <> 'settled') "
            + "UNION ALL "
            + "SELECT 'operation' AS category, o.id, o.position FROM operations o WHERE o.detail_available = 1 AND o.state = 'settled' AND o.position < @cutoff AND NOT EXISTS (SELECT 1 FROM attempts a WHERE a.operation_id = o.id AND a.state = 'running') AND (o.kind <> 'model' OR NOT EXISTS (SELECT 1 FROM operations child WHERE child.parent_id = o.id AND child.state <> 'settled')) "
            + "UNION ALL "
            + "SELECT 'observation' AS category, x.id, x.position FROM observations x JOIN operations o ON o.id = x.operation_id WHERE x.detail_available = 1 AND x.position < @cutoff AND o.state = 'settled' AND NOT EXISTS (SELECT 1 FROM attempts a WHERE a.operation_id = o.id AND a.state = 'running') AND (x.creates_event = 0 OR EXISTS (SELECT 1 FROM events e WHERE e.id = x.id AND e.state = 'settled'))"
            + ") ORDER BY position, category, id LIMIT @limit;"

        parameter command "@cutoff" cutoff
        parameter command "@limit" (int64 maximum + 1L)
        use reader = command.ExecuteReader()
        let references = ResizeArray<DetailReference>()

        while reader.Read() do
            references.Add
                { category = reader.GetString 0
                  id = reader.GetString 1
                  position = reader.GetInt64 2 }

        List.ofSeq references

    let private retireDetails
        limits
        protectedOperations
        eventsWithEvidence
        historyWithEvidence
        cutoff
        connection
        transaction
        =
        let selected =
            detailReferences limits.maximumScannedRows cutoff connection transaction

        let scanComplete = selected.Length <= limits.maximumScannedRows

        let eligible =
            selected
            |> List.truncate limits.maximumScannedRows
            |> List.filter (fun reference ->
                let retainedByHistory =
                    Set.contains (historyId reference.category reference.id) historyWithEvidence

                if retainedByHistory then
                    false
                else
                    match reference.category with
                    | "event" -> not (Set.contains reference.id eventsWithEvidence)
                    | "operation" -> not (Set.contains reference.id protectedOperations)
                    | "observation" -> not (Set.contains reference.id eventsWithEvidence)
                    | _ -> invalidOp ("invalid detail category " + reference.category))

        let retired = eligible |> List.truncate limits.maximumRowsPerPass

        let mutable events = 0
        let mutable operations = 0
        let mutable observations = 0

        for reference in retired do
            let table =
                match reference.category with
                | "event" ->
                    events <- events + 1
                    "events"
                | "operation" ->
                    operations <- operations + 1
                    "operations"
                | "observation" ->
                    observations <- observations + 1
                    "observations"
                | _ -> invalidOp ("invalid detail category " + reference.category)

            let changed =
                execute
                    connection
                    transaction
                    (sprintf
                        "UPDATE %s SET payload = X'', detail_available = 0 WHERE id = @id AND detail_available = 1;"
                        table)
                    [ "@id", box reference.id ]

            if changed <> 1 then
                invalidOp "selected retention detail changed before retirement"

        events, operations, observations, scanComplete && eligible.Length <= limits.maximumRowsPerPass

    let private isLowerHex value =
        value >= byte '0' && value <= byte '9' || value >= byte 'a' && value <= byte 'f'

    let private findDigests (bytes: byte[]) (digests: Collections.Generic.HashSet<string>) =
        if not (isNull bytes) && bytes.Length >= 64 then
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
        "SELECT payload, category, position FROM ("
        + "SELECT payload, 0 AS category, 0 AS position FROM state "
        + "UNION ALL SELECT payload, 1 AS category, position FROM events WHERE detail_available = 1 "
        + "UNION ALL SELECT payload, 2 AS category, position FROM operations WHERE detail_available = 1 "
        + "UNION ALL SELECT payload, 3 AS category, position FROM observations WHERE detail_available = 1"
        + ")"

    let private scanRetainedDigests maximum (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use count = connection.CreateCommand()
        count.Transaction <- transaction
        count.CommandText <- "SELECT COUNT(*) FROM (" + retainedPayloads + ");"
        let total = count.ExecuteScalar() |> Convert.ToInt64

        if total > int64 maximum then
            None
        else
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- retainedPayloads + " ORDER BY category, position;"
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

            command.CommandText <- "SELECT digest FROM content_objects ORDER BY created_at, digest LIMIT @limit;"

            parameter command "@limit" (int64 limits.maximumScannedRows + 1L)
            use reader = command.ExecuteReader()
            let mutable scanned = 0
            let mutable catalogComplete = true
            let candidates = ResizeArray<string>()

            while reader.Read() do
                scanned <- scanned + 1

                if scanned > limits.maximumScannedRows then
                    catalogComplete <- false
                elif candidates.Count <= limits.maximumContentObjectsPerPass then
                    let digest = reader.GetString 0

                    if not (referenced.Contains digest) then
                        candidates.Add digest

            reader.Close()

            let selected =
                candidates |> Seq.truncate limits.maximumContentObjectsPerPass |> List.ofSeq

            for digest in selected do
                let changed =
                    execute
                        connection
                        transaction
                        "DELETE FROM content_objects WHERE digest = @digest;"
                        [ "@digest", box digest ]

                if changed <> 1 then
                    invalidOp "selected content object changed before collection"

            selected, catalogComplete && candidates.Count <= limits.maximumContentObjectsPerPass

    let private databasePass limits protectedOperations store =
        AgentStore.writeTransaction store (fun connection transaction ->
            let stateRow = readState connection transaction

            let state =
                Codec.decode<AgentState> stateRow.payload
                |> Result.defaultWith (fun failure -> invalidOp ("invalid current state: " + failure))

            let eventsWithEvidence, historyWithEvidence = evidenceDependencies state

            let protectedOperations =
                expandProtectedOperations limits.maximumScannedRows connection transaction protectedOperations

            let cutoff = max 1L (stateRow.nextPosition - limits.retainedPositions)

            let events, operations, observations, detailComplete =
                retireDetails
                    limits
                    protectedOperations
                    eventsWithEvidence
                    historyWithEvidence
                    cutoff
                    connection
                    transaction

            let collected, contentComplete = collectContent limits connection transaction

            Ok
                { eventsRetired = events
                  operationsRetired = operations
                  observationsRetired = observations
                  collectedDigests = collected
                  detailScanComplete = detailComplete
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
            && (nonce |> Seq.forall (fun value -> Char.IsAsciiHexDigit value))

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
                        let name = Path.GetFileName path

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
                    databasePass limits protectedOperations store
                    |> Result.mapError AgentRetentionFailure.Store
                    |> Result.map (fun database ->
                        let orphans, filesComplete = collectFiles limits database.collectedDigests store

                        { eventsRetired = database.eventsRetired
                          operationsRetired = database.operationsRetired
                          observationsRetired = database.observationsRetired
                          contentObjectsCollected = database.collectedDigests.Length
                          orphanFilesCollected = orphans
                          detailScanComplete = database.detailScanComplete
                          contentScanComplete = database.contentScanComplete
                          fileCleanupComplete = filesComplete }))
