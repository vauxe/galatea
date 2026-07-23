namespace Galatea.Runtime

open System
open System.IO
open System.Security.Cryptography
open Galatea.Core
open Microsoft.Data.Sqlite

module Store =

    type ProviderArtifactWindow =
        { availableNewestFirst: ProviderArtifact list
          cutoff: (SemanticSeq * int64) option }

    type BoundedStoredScan<'Record> =
        { records: 'Record list
          materializedUtf8Bytes: int64
          sourceExists: bool
          nextBefore: SemanticSeq option }

    type private StoredValueSize =
        { sequence: SemanticSeq
          utf8Bytes: int64 }

    type private ProviderArtifactMetadata =
        { replySeq: SemanticSeq
          basedOn: SemanticSeq
          frameDigest: Digest
          model: ModelIdentity
          provider: string
          endpoint: string
          credentialPrincipal: string
          authorityRevision: AuthorityRevision
          catalogRevision: CatalogRevision
          artifactDigest: Digest
          artifactUtf8Bytes: int64 }

    type private StoredModelAttempt =
        { frameDigest: Digest
          model: ModelIdentity
          provider: string
          endpoint: string
          credentialPrincipal: string
          authorityRevision: AuthorityRevision
          catalogRevision: CatalogRevision
          toolAuthorityRevision: AuthorityRevision
          bindingSetDigest: Digest
          admissionCapacityUnits: int }

    type private StoredEffectAttempt =
        { contract: ToolContractRef
          args: ToolArgs
          implementationDigest: Digest
          authorityRevision: AuthorityRevision
          catalogRevision: CatalogRevision
          bindingSetDigest: Digest }

    type private ModelActivationFacts =
        { authorityRevisions: Collections.Generic.HashSet<AuthorityRevision>
          catalogRevisions: Collections.Generic.HashSet<CatalogRevision>
          bindingSets: Collections.Generic.HashSet<Digest * CatalogRevision * AuthorityRevision> }

    type internal RecoveryFacts =
        { storeIdentity: Guid
          snapshot: State option
          blockingEffects: EffectAttempt list
          pendingDeliveries: PendingDelivery list }

    type SemanticHistoryRecord =
        { record: SemanticRecord
          tool: ToolName option }

    let statePath (dir: string) = Path.Combine(dir, "state.sqlite")

    let private sequenceValue (SemanticSeq sequence) = sequence

    let internal nextSequenceValue current =
        if current < 0L || current = Int64.MaxValue then
            raise (InvalidOperationException "semantic sequence space is exhausted or corrupt")

        current + 1L

    let private authorityRevisionValue (AuthorityRevision revision) = revision
    let private catalogRevisionValue (CatalogRevision revision) = revision
    let private digestValue (Digest value) = value

    let private addStoredSize total value =
        if value < 0L then
            failwith "state.sqlite contains a negative stored-value byte length"
        elif total > Int64.MaxValue - value then
            Int64.MaxValue
        else
            total + value

    let private validateStoredScanBounds maxRecords maxUtf8Bytes =
        if maxRecords < 1 || maxRecords > 4096 then
            invalidArg (nameof maxRecords) "the stored scan record limit must be between 1 and 4096"

        if maxUtf8Bytes < 1L || maxUtf8Bytes > int64 Int32.MaxValue then
            invalidArg (nameof maxUtf8Bytes) "the stored scan byte limit must be between 1 and 2147483647"

    let private boundedStoredPrefix maxRecords maxUtf8Bytes (candidates: StoredValueSize list) =
        let selected = Collections.Generic.List<StoredValueSize>()
        let mutable materializedUtf8Bytes = 0L
        let mutable accepting = true

        for candidate in candidates |> Seq.truncate maxRecords do
            if candidate.utf8Bytes < 0L then
                failwith "state.sqlite contains a negative stored-value byte length"

            if accepting then
                let fits = candidate.utf8Bytes <= maxUtf8Bytes - materializedUtf8Bytes

                // One durable record is the indivisible minimum. Its own complete-value limit remains authoritative;
                // the aggregate scan bound prevents a page or result set from multiplying that cost.
                if selected.Count = 0 || fits then
                    selected.Add candidate
                    materializedUtf8Bytes <- addStoredSize materializedUtf8Bytes candidate.utf8Bytes
                else
                    accepting <- false

        let selected = List.ofSeq selected
        let hasMore = List.length selected < List.length candidates

        let nextBefore =
            if hasMore then
                selected |> List.tryLast |> Option.map _.sequence
            else
                None

        selected, materializedUtf8Bytes, nextBefore

    let private callIdText (ToolCallId(SemanticSeq sequence, index)) = sprintf "%d:%d" sequence index

    // The expressed text of a committed reply, rendered the same way at admission (to decide whether a delivery is
    // owed) and at read (to produce it). Nothing derived is stored.
    let private renderedReplyText (parts: ReplyPart list) =
        parts
        |> List.choose (function
            | ReplyPart.Content value -> Some(ContentPart.render value)
            | ReplyPart.ToolCall _ -> None)
        |> String.concat ""

    let private openConnectionWithMode mode (dir: string) =
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- statePath dir
        builder.Mode <- mode
        builder.Pooling <- false
        let connection = new SqliteConnection(builder.ToString())
        connection.Open()

        use command = connection.CreateCommand()
        command.CommandText <- "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;"
        command.ExecuteNonQuery() |> ignore
        connection

    let private openConnection dir =
        openConnectionWithMode SqliteOpenMode.ReadWrite dir

    let private parameter (command: SqliteCommand) (name: string) (value: obj) =
        command.Parameters.AddWithValue(name, value) |> ignore

    let private execute (connection: SqliteConnection) (sql: string) =
        use command = connection.CreateCommand()
        command.CommandText <- sql
        command.ExecuteNonQuery() |> ignore

    let private scalar (connection: SqliteConnection) (sql: string) : obj =
        use command = connection.CreateCommand()
        command.CommandText <- sql
        command.ExecuteScalar()

    let private parseStoreIdentity (value: obj) =
        match value with
        | :? string as value ->
            match Guid.TryParseExact(value, "D") with
            | true, identity when identity <> Guid.Empty -> identity
            | _ -> invalidOp "state.sqlite store_id must be a non-empty UUID"
        | _ -> invalidOp "state.sqlite is missing its store_id"

    let private readStoreIdentity (connection: SqliteConnection) =
        scalar connection "SELECT value FROM metadata WHERE key='store_id';"
        |> parseStoreIdentity

    let private readStoreIdentityInTransaction (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT value FROM metadata WHERE key='store_id';"
        command.ExecuteScalar() |> parseStoreIdentity

    let private requiredTables =
        set
            [ "metadata"
              "semantic_events"
              "inputs"
              "snapshots"
              "model_attempts"
              "effect_attempts"
              "deliveries"
              "provider_artifacts"
              "genesis"
              "authority_revisions"
              "catalog_revisions"
              "binding_sets"
              "catalog_bindings"
              "wakes" ]

    let private ensureSchema (connection: SqliteConnection) =
        execute connection "PRAGMA journal_mode=DELETE;"

        use transaction = connection.BeginTransaction()
        use schema = connection.CreateCommand()
        schema.Transaction <- transaction

        schema.CommandText <-
            """
            CREATE TABLE metadata (
                key TEXT NOT NULL PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE semantic_events (
                seq INTEGER NOT NULL PRIMARY KEY CHECK (seq > 0),
                ts INTEGER NOT NULL,
                event_json TEXT NOT NULL
            );
            CREATE TABLE inputs (
                principal TEXT NOT NULL,
                input_id TEXT NOT NULL,
                payload_digest TEXT NOT NULL,
                seq INTEGER NOT NULL UNIQUE REFERENCES semantic_events(seq),
                PRIMARY KEY (principal, input_id)
            );
            CREATE TABLE snapshots (
                id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                watermark INTEGER NOT NULL CHECK (watermark >= 0),
                phase_json TEXT NOT NULL
            );
            CREATE TABLE authority_revisions (
                revision TEXT NOT NULL PRIMARY KEY,
                payload_json TEXT NOT NULL
            );
            CREATE TABLE catalog_revisions (
                revision TEXT NOT NULL PRIMARY KEY,
                catalog_json TEXT NOT NULL
            );
            CREATE TABLE binding_sets (
                revision TEXT NOT NULL PRIMARY KEY,
                catalog_revision TEXT NOT NULL REFERENCES catalog_revisions(revision),
                authority_revision TEXT NOT NULL REFERENCES authority_revisions(revision)
            );
            CREATE TABLE catalog_bindings (
                binding_revision TEXT NOT NULL,
                contract_digest TEXT NOT NULL,
                implementation_digest TEXT NOT NULL,
                PRIMARY KEY (binding_revision, contract_digest),
                FOREIGN KEY (binding_revision) REFERENCES binding_sets(revision)
            );
            CREATE TABLE model_attempts (
                id TEXT NOT NULL PRIMARY KEY,
                based_on INTEGER NOT NULL UNIQUE CHECK (based_on >= 0),
                status TEXT NOT NULL CHECK (status IN ('Open','Accepted','Failed','Interrupted')),
                error TEXT,
                reply_seq INTEGER UNIQUE REFERENCES semantic_events(seq),
                attempt_json TEXT NOT NULL,
                CHECK (
                    (status = 'Open' AND error IS NULL AND reply_seq IS NULL)
                    OR (status = 'Accepted' AND error IS NULL AND reply_seq IS NOT NULL)
                    OR (status IN ('Failed','Interrupted') AND error IS NOT NULL AND length(trim(error)) > 0 AND reply_seq IS NULL)
                )
            );
            CREATE UNIQUE INDEX model_attempts_one_open ON model_attempts((1)) WHERE status='Open';
            CREATE TABLE effect_attempts (
                reply_seq INTEGER NOT NULL REFERENCES semantic_events(seq),
                call_index INTEGER NOT NULL CHECK (call_index >= 0),
                status TEXT NOT NULL CHECK (status IN ('Open','Barrier','Closed')),
                outcome_seq INTEGER UNIQUE REFERENCES semantic_events(seq),
                attempt_json TEXT NOT NULL,
                PRIMARY KEY (reply_seq, call_index),
                CHECK ((status = 'Open' AND outcome_seq IS NULL) OR (status <> 'Open' AND outcome_seq IS NOT NULL))
            );
            CREATE UNIQUE INDEX effect_attempts_one_blocking ON effect_attempts((1)) WHERE status IN ('Open','Barrier');
            CREATE TABLE deliveries (
                seq INTEGER NOT NULL PRIMARY KEY REFERENCES semantic_events(seq),
                status TEXT NOT NULL CHECK (status IN ('Pending','Delivered'))
            );
            CREATE INDEX deliveries_pending ON deliveries(seq) WHERE status='Pending';
            CREATE TABLE provider_artifacts (
                reply_seq INTEGER NOT NULL PRIMARY KEY REFERENCES semantic_events(seq),
                artifact_digest TEXT NOT NULL CHECK (length(trim(artifact_digest)) > 0),
                artifact_utf8_bytes INTEGER NOT NULL CHECK (artifact_utf8_bytes >= 0 AND artifact_utf8_bytes <= 2147483647),
                artifact BLOB NOT NULL
            );
            CREATE TABLE genesis (
                id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                genesis_json TEXT NOT NULL
            );
            CREATE TABLE wakes (
                ms INTEGER NOT NULL PRIMARY KEY
            );
            INSERT INTO metadata(key, value) VALUES ('schema_version', '1');
            """

        schema.ExecuteNonQuery() |> ignore

        use identity = connection.CreateCommand()
        identity.Transaction <- transaction
        identity.CommandText <- "INSERT INTO metadata(key, value) VALUES ('store_id', @store_id);"
        parameter identity "@store_id" (Guid.NewGuid().ToString "D")
        identity.ExecuteNonQuery() |> ignore
        transaction.Commit()

    let private tableNames (connection: SqliteConnection) =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT name FROM sqlite_master WHERE type='table';"
        use reader = command.ExecuteReader()
        let names = ResizeArray<string>()

        while reader.Read() do
            names.Add(reader.GetString 0)

        Set.ofSeq names

    let private columnNames (connection: SqliteConnection) table =
        use command = connection.CreateCommand()
        command.CommandText <- sprintf "PRAGMA table_info(%s);" table
        use reader = command.ExecuteReader()
        let names = ResizeArray<string>()

        while reader.Read() do
            names.Add(reader.GetString 1)

        Set.ofSeq names

    let private indexDefinitions (connection: SqliteConnection) =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT name, sql FROM sqlite_master WHERE type='index' AND sql IS NOT NULL;"
        use reader = command.ExecuteReader()
        let definitions = ResizeArray<string * string>()

        while reader.Read() do
            definitions.Add(reader.GetString 0, reader.GetString 1)

        Map.ofSeq definitions

    let private requiredIndexes =
        Map.ofList
            [ "model_attempts_one_open",
              "CREATE UNIQUE INDEX model_attempts_one_open ON model_attempts((1)) WHERE status='Open'"
              "effect_attempts_one_blocking",
              "CREATE UNIQUE INDEX effect_attempts_one_blocking ON effect_attempts((1)) WHERE status IN ('Open','Barrier')"
              "deliveries_pending", "CREATE INDEX deliveries_pending ON deliveries(seq) WHERE status='Pending'" ]

    let private validateSchema (connection: SqliteConnection) =
        let present = tableNames connection

        if not (Set.isSubset requiredTables present) then
            let missing = Set.difference requiredTables present |> String.concat ", "
            failwithf "state.sqlite uses an unsupported development schema (missing: %s); choose a new store" missing

        let version =
            scalar connection "SELECT value FROM metadata WHERE key='schema_version';"

        if not (obj.Equals(version, "1")) then
            failwithf "state.sqlite schema_version %O is unsupported" version

        let semanticColumns = columnNames connection "semantic_events"
        let expectedSemanticColumns = set [ "seq"; "ts"; "event_json" ]

        if semanticColumns <> expectedSemanticColumns then
            failwith "state.sqlite uses an unsupported development semantic-event schema; choose a new store"

        let snapshotColumns = columnNames connection "snapshots"
        let expectedSnapshotColumns = set [ "id"; "watermark"; "phase_json" ]

        if snapshotColumns <> expectedSnapshotColumns then
            failwith "state.sqlite uses an unsupported development snapshot schema; choose a new store"

        let deliveryColumns = columnNames connection "deliveries"
        let expectedDeliveryColumns = set [ "seq"; "status" ]

        if deliveryColumns <> expectedDeliveryColumns then
            failwith "state.sqlite uses an unsupported development delivery schema; choose a new store"

        let artifactColumns = columnNames connection "provider_artifacts"

        let expectedArtifactColumns =
            set [ "reply_seq"; "artifact_digest"; "artifact_utf8_bytes"; "artifact" ]

        if artifactColumns <> expectedArtifactColumns then
            failwith "state.sqlite uses an unsupported development provider-artifact schema; choose a new store"

        let identity = readStoreIdentity connection
        let presentIndexes = indexDefinitions connection

        for KeyValue(name, expected) in requiredIndexes do
            match Map.tryFind name presentIndexes with
            | Some actual when String.Equals(actual, expected, StringComparison.Ordinal) -> ()
            | _ ->
                failwithf
                    "state.sqlite uses an unsupported development schema (missing or incompatible index: %s); choose a new store"
                    name

        identity

    let internal storeIdentity (dir: string) =
        use connection = openConnectionWithMode SqliteOpenMode.ReadOnly dir
        validateSchema connection

    let init (dir: string) =
        Directory.CreateDirectory dir |> ignore
        let creating = not (File.Exists(statePath dir))

        let mode =
            if creating then
                SqliteOpenMode.ReadWriteCreate
            else
                SqliteOpenMode.ReadWrite

        use connection = openConnectionWithMode mode dir

        if creating || Set.isEmpty (tableNames connection) then
            ensureSchema connection
        else
            validateSchema connection |> ignore

        for child in [ "memory"; "blobs" ] do
            Directory.CreateDirectory(Path.Combine(dir, child)) |> ignore

    let acquireLock (dir: string) : Result<IDisposable, exn> =
        try
            Directory.CreateDirectory dir |> ignore

            new FileStream(Path.Combine(dir, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
            :> IDisposable
            |> Ok
        with error ->
            Error error

    let private digest (text: string) =
        SHA256.HashData(Utf8.encode text)
        |> Array.map (fun (value: byte) -> value.ToString "x2")
        |> String.concat ""

    let private currentHead (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT COALESCE(MAX(seq), 0) FROM semantic_events;"
        command.ExecuteScalar() |> Convert.ToInt64

    let private requireGenesis (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT EXISTS(SELECT 1 FROM genesis WHERE id=1);"

        if Convert.ToInt64(command.ExecuteScalar()) <> 1L then
            failwith "semantic work requires authoritative genesis"

    let private requireStateHead (expected: int64) (state: State) =
        if sequenceValue state.head <> expected then
            failwithf "state head %d does not match semantic sequence %d" (sequenceValue state.head) expected

    let private currentState (connection: SqliteConnection) (transaction: SqliteTransaction) (head: int64) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT watermark, phase_json FROM snapshots WHERE id=1;"
        use reader = command.ExecuteReader()

        if reader.Read() then
            let watermark = reader.GetInt64 0
            let phase = Json.deserialize<Phase> (reader.GetString 1)

            if watermark <> head then
                failwith "the semantic snapshot does not match semantic history"

            { head = SemanticSeq watermark
              phase = phase }
        elif head = 0L then
            State.initial
        else
            failwith "semantic history has no snapshot"

    let private insertSemantic
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (timestamp: int64)
        (event: Event)
        (state: State)
        =
        requireGenesis connection transaction
        let head = currentHead connection transaction
        let sequence = nextSequenceValue head
        let before = currentState connection transaction head

        let expected =
            Decide.decide before event
            |> Option.defaultWith (fun () -> failwithf "semantic event at sequence %d is not admissible" sequence)

        if expected <> state then
            failwithf "supplied state does not equal the fold at semantic sequence %d" sequence

        requireStateHead sequence state
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "INSERT INTO semantic_events(seq, ts, event_json) VALUES (@seq, @ts, @event);"

        parameter command "@seq" sequence
        parameter command "@ts" timestamp
        parameter command "@event" (Json.serialize event)
        command.ExecuteNonQuery() |> ignore
        SemanticSeq sequence

    let private writeSnapshot
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (watermark: SemanticSeq)
        (state: State)
        =
        requireStateHead (sequenceValue watermark) state
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            """
            INSERT INTO snapshots(id, watermark, phase_json) VALUES (1, @watermark, @phase)
            ON CONFLICT(id) DO UPDATE SET watermark=excluded.watermark, phase_json=excluded.phase_json;
            """

        parameter command "@watermark" (sequenceValue watermark)
        parameter command "@phase" (Json.serialize state.phase)
        command.ExecuteNonQuery() |> ignore

    let private readSnapshotInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        : State option =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT watermark, phase_json FROM snapshots WHERE id=1;"
        use reader = command.ExecuteReader()

        if reader.Read() then
            let watermark = SemanticSeq(reader.GetInt64 0)
            let phase = Json.deserialize<Phase> (reader.GetString 1)

            Some { head = watermark; phase = phase }
        else
            None

    let readSnapshot (dir: string) : State option =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        let snapshot = readSnapshotInTransaction connection transaction
        transaction.Commit()
        snapshot

    let private readSemanticRecord (reader: SqliteDataReader) =
        { sequence = SemanticSeq(reader.GetInt64 0)
          timestamp = reader.GetInt64 1
          event = Json.deserialize<Event> (reader.GetString 2) }

    let private requireNextSemantic previous (record: SemanticRecord) =
        let (SemanticSeq current) = record.sequence

        if previous = Int64.MaxValue || current <> previous + 1L then
            failwith "semantic history is not a gapless sequence from genesis"

        current

    let readSemanticPageAfter (dir: string) (watermark: SemanticSeq) (limit: int) : SemanticRecord list =
        if limit < 1 || limit > 256 then
            invalidArg (nameof limit) "semantic history page size must be between 1 and 256"

        let (SemanticSeq requested) = watermark

        if requested < 0L then
            invalidArg (nameof watermark) "a semantic watermark cannot be negative"

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()

        if requested > 0L then
            use cursor = connection.CreateCommand()
            cursor.Transaction <- transaction
            cursor.CommandText <- "SELECT 1 FROM semantic_events WHERE seq=@watermark;"
            parameter cursor "@watermark" requested

            if isNull (cursor.ExecuteScalar()) then
                failwith "semantic history is not a gapless sequence from genesis"

        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT seq, ts, event_json FROM semantic_events WHERE seq > @watermark ORDER BY seq LIMIT @limit;"

        parameter command "@watermark" requested
        parameter command "@limit" limit
        use reader = command.ExecuteReader()
        let records = ResizeArray<SemanticRecord>()
        let mutable previous = requested

        while reader.Read() do
            let record = readSemanticRecord reader
            previous <- requireNextSemantic previous record
            records.Add record

        transaction.Commit()
        List.ofSeq records

    let foldSemantic (dir: string) (folder: 'state -> SemanticRecord -> 'state) (initial: 'state) : 'state =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT seq, ts, event_json FROM semantic_events ORDER BY seq;"
        use reader = command.ExecuteReader()
        let mutable state = initial
        let mutable previous = 0L

        while reader.Read() do
            let record = readSemanticRecord reader
            previous <- requireNextSemantic previous record
            state <- folder state record

        transaction.Commit()
        state

    let private attributeHistoryPage
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (records: SemanticRecord list)
        =
        let recordsBySequence =
            records |> List.map (fun record -> record.sequence, record) |> Map.ofList

        let replySequences =
            records
            |> List.choose (fun record ->
                match record.event with
                | ToolResolved(ToolCallId(replySequence, _), _) -> Some replySequence
                | Input _
                | Reply _ -> None)
            |> Set.ofList

        let mutable additionalUtf8Bytes = 0L

        let toolByCall =
            (Map.empty, replySequences)
            ||> Set.fold (fun known replySequence ->
                let event =
                    match Map.tryFind replySequence recordsBySequence with
                    | Some record -> record.event
                    | None ->
                        use command = connection.CreateCommand()
                        command.Transaction <- transaction

                        command.CommandText <-
                            "SELECT event_json, octet_length(event_json) FROM semantic_events WHERE seq=@seq;"

                        parameter command "@seq" (sequenceValue replySequence)
                        use reader = command.ExecuteReader()

                        if not (reader.Read()) then
                            failwithf "tool result references missing semantic reply %A" replySequence

                        additionalUtf8Bytes <- addStoredSize additionalUtf8Bytes (reader.GetInt64 1)
                        Json.deserialize<Event> (reader.GetString 0)

                match event with
                | Reply parts ->
                    (known, ReplyPart.calls replySequence parts)
                    ||> List.fold (fun calls call -> Map.add call.id call.contract.name calls)
                | _ -> failwithf "tool result references non-reply semantic event %A" replySequence)

        let attributed =
            records
            |> List.map (fun record ->
                let tool =
                    match record.event with
                    | ToolResolved(callId, _) ->
                        toolByCall
                        |> Map.tryFind callId
                        |> Option.defaultWith (fun () -> failwithf "tool result %A has no recorded call" callId)
                        |> Some
                    | Input _
                    | Reply _ -> None

                { record = record; tool = tool })

        attributed, additionalUtf8Bytes

    let scanSemanticBefore
        (dir: string)
        (before: SemanticSeq option)
        (maxRecords: int)
        (maxUtf8Bytes: int64)
        : BoundedStoredScan<SemanticHistoryRecord> =
        before
        |> Option.iter (fun (SemanticSeq sequence) ->
            if sequence < 1L then
                invalidArg (nameof before) "semantic history cursor must be positive")

        validateStoredScanBounds maxRecords maxUtf8Bytes

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()

        let sourceExists =
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- "SELECT EXISTS(SELECT 1 FROM semantic_events);"
            Convert.ToInt64(command.ExecuteScalar()) <> 0L

        let candidates =
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                match before with
                | Some sequence ->
                    parameter command "@before" (sequenceValue sequence)

                    "SELECT seq, octet_length(event_json) FROM semantic_events WHERE seq < @before ORDER BY seq DESC LIMIT @limit;"
                | None -> "SELECT seq, octet_length(event_json) FROM semantic_events ORDER BY seq DESC LIMIT @limit;"

            parameter command "@limit" (maxRecords + 1)
            use reader = command.ExecuteReader()
            let values = ResizeArray<StoredValueSize>()

            while reader.Read() do
                values.Add
                    { sequence = SemanticSeq(reader.GetInt64 0)
                      utf8Bytes = reader.GetInt64 1 }

            List.ofSeq values

        let selected, selectedUtf8Bytes, nextBefore =
            boundedStoredPrefix maxRecords maxUtf8Bytes candidates

        let records, attributionUtf8Bytes =
            match selected with
            | [] -> [], 0L
            | _ ->
                let newest = selected.Head.sequence
                let oldest = (List.last selected).sequence
                use command = connection.CreateCommand()
                command.Transaction <- transaction

                command.CommandText <-
                    "SELECT seq, ts, event_json FROM semantic_events WHERE seq <= @newest AND seq >= @oldest ORDER BY seq DESC;"

                parameter command "@newest" (sequenceValue newest)
                parameter command "@oldest" (sequenceValue oldest)
                use reader = command.ExecuteReader()
                let values = ResizeArray<SemanticRecord>()

                while reader.Read() do
                    values.Add(readSemanticRecord reader)

                let values: SemanticRecord list = List.ofSeq values

                if
                    List.map (fun (value: SemanticRecord) -> value.sequence) values
                    <> List.map _.sequence selected
                then
                    failwith "semantic history scan changed between metadata selection and event materialization"

                attributeHistoryPage connection transaction values

        transaction.Commit()

        { records = records
          materializedUtf8Bytes = addStoredSize selectedUtf8Bytes attributionUtf8Bytes
          sourceExists = sourceExists
          nextBefore = nextBefore }

    let private inputIdentityAndDigest (input: AttributedInput) =
        match AttributedInput.validate input with
        | Ok() -> ()
        | Error reason -> invalidArg "input" reason

        let (InputId inputId) = input.inputId
        let (Principal principal) = input.principal
        let payloadDigest = digest (Json.serialize input)
        inputId, principal, payloadDigest

    let private effectCoordinates (ToolCallId(SemanticSeq replySequence, index)) = replySequence, index

    let private storedEffectAttempt (attempt: EffectAttempt) : StoredEffectAttempt =
        { contract = attempt.call.contract
          args = attempt.call.args
          implementationDigest = attempt.implementationDigest
          authorityRevision = attempt.activation.authorityRevision
          catalogRevision = attempt.activation.catalogRevision
          bindingSetDigest = attempt.activation.bindingSetDigest }

    let private parseEffectAttempt
        storedReplySequence
        storedCallIndex
        storedStatus
        storedOutcomeSequence
        outcomeEventJson
        json
        =
        let stored = Json.deserialize<StoredEffectAttempt> json
        let callId = ToolCallId(SemanticSeq storedReplySequence, storedCallIndex)

        let resolvedOutcome () =
            match storedOutcomeSequence, outcomeEventJson with
            | Some sequence, Some eventJson ->
                match Json.deserialize<Event> eventJson with
                | ToolResolved(eventCallId, outcome) when eventCallId = callId -> sequence, outcome
                | _ -> failwithf "effect attempt %s has invalid semantic outcome lineage" (callIdText callId)
            | _ -> failwithf "effect attempt %s has a missing semantic outcome" (callIdText callId)

        let progress =
            match storedStatus, storedOutcomeSequence, outcomeEventJson with
            | "Open", None, None -> EffectAttemptProgress.Open
            | "Barrier", Some _, Some _ ->
                let sequence, outcome = resolvedOutcome ()

                match outcome with
                | Refused _ -> failwithf "refused effect attempt %s cannot remain live" (callIdText callId)
                | _ -> EffectAttemptProgress.Barrier(sequence, outcome)
            | "Closed", Some _, Some _ ->
                let sequence, outcome = resolvedOutcome ()
                EffectAttemptProgress.Closed(sequence, outcome)
            | _ -> failwithf "effect attempt %s has inconsistent relational progress" (callIdText callId)

        { call =
            { id = callId
              contract = stored.contract
              args = stored.args }
          implementationDigest = stored.implementationDigest
          activation =
            { authorityRevision = stored.authorityRevision
              catalogRevision = stored.catalogRevision
              bindingSetDigest = stored.bindingSetDigest }
          progress = progress }

    let private readEffectAttemptRow (reader: SqliteDataReader) =
        let outcomeSequence =
            if reader.IsDBNull 3 then
                None
            else
                Some(SemanticSeq(reader.GetInt64 3))

        let outcomeEvent = if reader.IsDBNull 5 then None else Some(reader.GetString 5)

        parseEffectAttempt
            (reader.GetInt64 0)
            (reader.GetInt32 1)
            (reader.GetString 2)
            outcomeSequence
            outcomeEvent
            (reader.GetString 4)

    let private readEffectAttempt (connection: SqliteConnection) (transaction: SqliteTransaction) (callId: ToolCallId) =
        let replySequence, index = effectCoordinates callId
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT e.reply_seq, e.call_index, e.status, e.outcome_seq, e.attempt_json, s.event_json FROM effect_attempts e LEFT JOIN semantic_events s ON s.seq=e.outcome_seq WHERE e.reply_seq=@reply_seq AND e.call_index=@call_index;"

        parameter command "@reply_seq" replySequence
        parameter command "@call_index" index
        use reader = command.ExecuteReader()

        if reader.Read() then
            Some(readEffectAttemptRow reader)
        else
            None

    let private storedModelAttempt (attempt: ModelAttempt) : StoredModelAttempt =
        { frameDigest = attempt.frameDigest
          model = attempt.binding.identity
          provider = attempt.binding.provider
          endpoint = attempt.binding.endpoint
          credentialPrincipal = attempt.binding.credentialPrincipal
          authorityRevision = attempt.binding.authorityRevision
          catalogRevision = attempt.toolActivation.catalogRevision
          toolAuthorityRevision = attempt.toolActivation.authorityRevision
          bindingSetDigest = attempt.toolActivation.bindingSetDigest
          admissionCapacityUnits = attempt.admissionCapacityUnits }

    let private modelProgressColumns progress =
        match progress with
        | ModelAttemptProgress.Open -> "Open", None, None
        | ModelAttemptProgress.Accepted replySequence -> "Accepted", None, Some replySequence
        | ModelAttemptProgress.Failed error -> "Failed", Some error, None
        | ModelAttemptProgress.Interrupted error -> "Interrupted", Some error, None

    let private validateModelAttemptShape (attempt: ModelAttempt) =
        if String.IsNullOrWhiteSpace attempt.id then
            invalidOp "a model attempt id cannot be blank"

        if sequenceValue attempt.basedOn < 0L then
            invalidOp (sprintf "model attempt %s has a negative semantic frontier" attempt.id)

        if attempt.admissionCapacityUnits <= 0 then
            invalidOp (sprintf "model attempt %s has a non-positive admission capacity" attempt.id)

        match attempt.progress with
        | ModelAttemptProgress.Failed error
        | ModelAttemptProgress.Interrupted error when String.IsNullOrWhiteSpace error ->
            invalidOp (sprintf "model attempt %s has a blank failure reason" attempt.id)
        | _ -> ()

    let private parseModelAttempt storedId storedBasedOn storedStatus storedError storedReplySequence json =
        let stored = Json.deserialize<StoredModelAttempt> json

        let progress =
            match storedStatus, storedError, storedReplySequence with
            | "Open", None, None -> ModelAttemptProgress.Open
            | "Accepted", None, Some sequence -> ModelAttemptProgress.Accepted sequence
            | "Failed", Some error, None when not (String.IsNullOrWhiteSpace error) -> ModelAttemptProgress.Failed error
            | "Interrupted", Some error, None when not (String.IsNullOrWhiteSpace error) ->
                ModelAttemptProgress.Interrupted error
            | _ -> failwithf "model attempt %s has inconsistent relational progress" storedId

        let attempt =
            { id = storedId
              basedOn = SemanticSeq storedBasedOn
              frameDigest = stored.frameDigest
              binding =
                { identity = stored.model
                  provider = stored.provider
                  endpoint = stored.endpoint
                  credentialPrincipal = stored.credentialPrincipal
                  authorityRevision = stored.authorityRevision }
              toolActivation =
                { catalogRevision = stored.catalogRevision
                  authorityRevision = stored.toolAuthorityRevision
                  bindingSetDigest = stored.bindingSetDigest }
              admissionCapacityUnits = stored.admissionCapacityUnits
              progress = progress }

        validateModelAttemptShape attempt
        attempt

    let private readModelAttemptRow (reader: SqliteDataReader) =
        let error = if reader.IsDBNull 3 then None else Some(reader.GetString 3)

        let replySequence =
            if reader.IsDBNull 4 then
                None
            else
                Some(SemanticSeq(reader.GetInt64 4))

        parseModelAttempt
            (reader.GetString 0)
            (reader.GetInt64 1)
            (reader.GetString 2)
            error
            replySequence
            (reader.GetString 5)

    let private blockingEffectCount (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT COUNT(*) FROM effect_attempts WHERE status IN ('Open','Barrier');"
        command.ExecuteScalar() |> Convert.ToInt64

    let private requireNoBlockingEffect (connection: SqliteConnection) (transaction: SqliteTransaction) =
        if blockingEffectCount connection transaction <> 0L then
            failwith "semantic work cannot overtake a blocking tool effect"

    let private inputAdmissionAvailableInTransaction (connection: SqliteConnection) (transaction: SqliteTransaction) =
        requireGenesis connection transaction
        let head = currentHead connection transaction
        let state = currentState connection transaction head

        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT EXISTS(SELECT 1 FROM model_attempts WHERE based_on=@head AND status IN ('Failed','Interrupted'));"

        parameter command "@head" head
        let hasPause = Convert.ToInt64(command.ExecuteScalar()) = 1L

        match state.phase with
        | Rest -> blockingEffectCount connection transaction = 0L
        | ModelDue -> hasPause && blockingEffectCount connection transaction = 0L
        | ToolsDue _ -> false

    let internal inputAdmissionAvailable (dir: string) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        let available = inputAdmissionAvailableInTransaction connection transaction
        transaction.Commit()
        available

    let private requireInputAdmissionAvailable (connection: SqliteConnection) (transaction: SqliteTransaction) =
        if not (inputAdmissionAvailableInTransaction connection transaction) then
            failwith "semantic input admission requires rest or a durable model pause"

    let checkInput (dir: string) (input: AttributedInput) : ExistingInput option =
        let inputId, principal, payloadDigest = inputIdentityAndDigest input
        use connection = openConnection dir
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT payload_digest, seq FROM inputs WHERE principal=@principal AND input_id=@input_id;"

        parameter command "@principal" principal
        parameter command "@input_id" inputId
        use reader = command.ExecuteReader()

        if reader.Read() then
            let storedDigest = reader.GetString 0
            let storedSequence = SemanticSeq(reader.GetInt64 1)

            if storedDigest = payloadDigest then
                Some(ExistingDuplicate storedSequence)
            else
                Some ExistingConflict
        else
            None

    let commitInput
        (dir: string)
        (timestamp: int64)
        (input: AttributedInput)
        (admittedContent: ContentPart list)
        (state: State)
        : InputCommit =
        let inputId, principal, payloadDigest = inputIdentityAndDigest input

        let admittedEvent =
            AttributedInput.admittedEvent input admittedContent
            |> Result.defaultWith (invalidArg "admittedContent")

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use existing = connection.CreateCommand()
        existing.Transaction <- transaction

        existing.CommandText <-
            "SELECT payload_digest, seq FROM inputs WHERE principal=@principal AND input_id=@input_id;"

        parameter existing "@principal" principal
        parameter existing "@input_id" inputId
        use reader = existing.ExecuteReader()

        if reader.Read() then
            let storedDigest = reader.GetString 0
            let storedSequence = SemanticSeq(reader.GetInt64 1)
            reader.Close()
            transaction.Commit()

            if storedDigest = payloadDigest then
                InputDuplicate storedSequence
            else
                InputConflict
        else
            reader.Close()
            requireInputAdmissionAvailable connection transaction
            let sequence = insertSemantic connection transaction timestamp admittedEvent state
            use insert = connection.CreateCommand()
            insert.Transaction <- transaction

            insert.CommandText <-
                "INSERT INTO inputs(principal, input_id, payload_digest, seq) VALUES (@principal, @input_id, @digest, @seq);"

            parameter insert "@principal" principal
            parameter insert "@input_id" inputId
            parameter insert "@digest" payloadDigest
            parameter insert "@seq" (sequenceValue sequence)
            insert.ExecuteNonQuery() |> ignore
            writeSnapshot connection transaction sequence state
            transaction.Commit()
            InputCommitted sequence

    let commitToolOutcomeWithoutEffect (dir: string) (timestamp: int64) (event: Event) (state: State) : SemanticSeq =
        match event with
        | ToolResolved(callId, _) ->
            use connection = openConnection dir
            use transaction = connection.BeginTransaction()

            use existing = connection.CreateCommand()
            existing.Transaction <- transaction
            let replySequence, index = effectCoordinates callId

            existing.CommandText <-
                "SELECT 1 FROM effect_attempts WHERE reply_seq=@reply_seq AND call_index=@call_index;"

            parameter existing "@reply_seq" replySequence
            parameter existing "@call_index" index

            if not (isNull (existing.ExecuteScalar())) then
                failwith "a tool outcome with an effect attempt must use the effect completion transaction"

            requireNoBlockingEffect connection transaction

            let sequence = insertSemantic connection transaction timestamp event state
            writeSnapshot connection transaction sequence state
            transaction.Commit()
            sequence
        | _ -> invalidArg "event" "only a tool outcome can commit through the no-effect path"

    let registerAuthority (dir: string) (authorityRevision: AuthorityRevision) (payload: string) =
        let revision = authorityRevisionValue authorityRevision
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use read = connection.CreateCommand()
        read.Transaction <- transaction
        read.CommandText <- "SELECT payload_json FROM authority_revisions WHERE revision=@revision;"
        parameter read "@revision" revision
        let existing = read.ExecuteScalar()

        if isNull existing then
            use insert = connection.CreateCommand()
            insert.Transaction <- transaction

            insert.CommandText <-
                "INSERT INTO authority_revisions(revision, payload_json) VALUES (@revision, @payload);"

            parameter insert "@revision" revision
            parameter insert "@payload" payload
            insert.ExecuteNonQuery() |> ignore
        elif unbox<string> existing <> payload then
            failwithf "revision %s was reused with conflicting content" revision

        transaction.Commit()

    let private requireRevision
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (table: string)
        (revision: string)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sprintf "SELECT COUNT(*) FROM %s WHERE revision=@revision;" table
        parameter command "@revision" revision

        if Convert.ToInt64(command.ExecuteScalar()) <> 1L then
            failwithf "unknown %s revision %s" table revision

    let private requireBindingSet
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (activation: ToolActivation)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT COUNT(*) FROM binding_sets WHERE revision=@revision AND catalog_revision=@catalog AND authority_revision=@authority;"

        parameter command "@revision" (digestValue activation.bindingSetDigest)
        parameter command "@catalog" (catalogRevisionValue activation.catalogRevision)
        parameter command "@authority" (authorityRevisionValue activation.authorityRevision)

        if Convert.ToInt64(command.ExecuteScalar()) <> 1L then
            failwith "unknown or inconsistent tool binding set"

    let registerCatalogBindings
        (dir: string)
        (activation: ToolActivation)
        (catalog: ToolCatalogView)
        (bindings: (ToolContractRef * Digest) list)
        =
        if activation.catalogRevision <> catalog.revision then
            invalidArg "activation" "tool activation must name its public catalog"

        let expected = catalog.tools |> List.map _.contract |> Set.ofList
        let provided = bindings |> List.map fst |> Set.ofList

        if expected <> provided || List.length bindings <> Set.count provided then
            invalidArg "bindings" "catalog activation requires exactly one implementation binding per tool contract"

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use readCatalog = connection.CreateCommand()
        readCatalog.Transaction <- transaction
        readCatalog.CommandText <- "SELECT catalog_json FROM catalog_revisions WHERE revision=@revision;"
        parameter readCatalog "@revision" (catalogRevisionValue catalog.revision)
        let catalogJson = Json.serialize catalog

        match readCatalog.ExecuteScalar() with
        | null ->
            use insertCatalog = connection.CreateCommand()
            insertCatalog.Transaction <- transaction

            insertCatalog.CommandText <-
                "INSERT INTO catalog_revisions(revision, catalog_json) VALUES (@revision, @catalog);"

            parameter insertCatalog "@revision" (catalogRevisionValue catalog.revision)
            parameter insertCatalog "@catalog" catalogJson
            insertCatalog.ExecuteNonQuery() |> ignore
        | existing when unbox<string> existing = catalogJson -> ()
        | _ -> failwithf "revision %s was reused with conflicting content" (catalogRevisionValue catalog.revision)

        requireRevision
            connection
            transaction
            "authority_revisions"
            (authorityRevisionValue activation.authorityRevision)

        let bindingRevision = digestValue activation.bindingSetDigest
        use readSet = connection.CreateCommand()
        readSet.Transaction <- transaction

        readSet.CommandText <- "SELECT catalog_revision, authority_revision FROM binding_sets WHERE revision=@revision;"

        parameter readSet "@revision" bindingRevision
        use setReader = readSet.ExecuteReader()

        if setReader.Read() then
            let storedCatalog = setReader.GetString 0
            let storedAuthority = setReader.GetString 1
            setReader.Close()

            if
                storedCatalog <> catalogRevisionValue catalog.revision
                || storedAuthority <> authorityRevisionValue activation.authorityRevision
            then
                failwith "binding-set revision was reused with different activation lineage"
        else
            setReader.Close()
            use insertSet = connection.CreateCommand()
            insertSet.Transaction <- transaction

            insertSet.CommandText <-
                "INSERT INTO binding_sets(revision, catalog_revision, authority_revision) VALUES (@revision, @catalog, @authority);"

            parameter insertSet "@revision" bindingRevision
            parameter insertSet "@catalog" (catalogRevisionValue catalog.revision)
            parameter insertSet "@authority" (authorityRevisionValue activation.authorityRevision)
            insertSet.ExecuteNonQuery() |> ignore

        for contract, implementation in bindings do
            let (Digest contractDigest) = contract.contractDigest
            let (Digest implementationDigest) = implementation
            use read = connection.CreateCommand()
            read.Transaction <- transaction

            read.CommandText <-
                "SELECT implementation_digest FROM catalog_bindings WHERE binding_revision=@revision AND contract_digest=@contract;"

            parameter read "@revision" bindingRevision
            parameter read "@contract" contractDigest

            match read.ExecuteScalar() with
            | null ->
                use insert = connection.CreateCommand()
                insert.Transaction <- transaction

                insert.CommandText <-
                    "INSERT INTO catalog_bindings(binding_revision, contract_digest, implementation_digest) VALUES (@revision, @contract, @implementation);"

                parameter insert "@revision" bindingRevision
                parameter insert "@contract" contractDigest
                parameter insert "@implementation" implementationDigest
                insert.ExecuteNonQuery() |> ignore
            | existing when unbox<string> existing = implementationDigest -> ()
            | _ -> failwith "catalog binding revision was reused with a different implementation"

        transaction.Commit()

    let createGenesis (dir: string) (genesis: GenesisRecord) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use read = connection.CreateCommand()
        read.Transaction <- transaction
        read.CommandText <- "SELECT genesis_json FROM genesis WHERE id=1;"
        let existing = read.ExecuteScalar()
        let json = Json.serialize genesis

        if isNull existing then
            if currentHead connection transaction <> 0L then
                failwith "genesis must precede semantic history"

            use insert = connection.CreateCommand()
            insert.Transaction <- transaction
            insert.CommandText <- "INSERT INTO genesis(id, genesis_json) VALUES (1, @genesis);"
            parameter insert "@genesis" json
            insert.ExecuteNonQuery() |> ignore
            writeSnapshot connection transaction (SemanticSeq 0L) State.initial
        elif unbox<string> existing <> json then
            failwith "conflicting genesis for existing store"

        transaction.Commit()

    let readGenesis (dir: string) : GenesisRecord option =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT genesis_json FROM genesis WHERE id=1;"

        match command.ExecuteScalar() with
        | null -> None
        | json -> Some(Json.deserialize<GenesisRecord> (unbox<string> json))

    let private requireModelActivation
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: ModelAttempt)
        =
        requireRevision
            connection
            transaction
            "authority_revisions"
            (authorityRevisionValue attempt.binding.authorityRevision)

        requireRevision
            connection
            transaction
            "authority_revisions"
            (authorityRevisionValue attempt.toolActivation.authorityRevision)

        requireRevision
            connection
            transaction
            "catalog_revisions"
            (catalogRevisionValue attempt.toolActivation.catalogRevision)

        requireBindingSet connection transaction attempt.toolActivation

    let openModelAttempt (dir: string) (attempt: ModelAttempt) =
        validateModelAttemptShape attempt

        if attempt.progress <> ModelAttemptProgress.Open then
            invalidArg "attempt" "a new model attempt must be Open"

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        let head = currentHead connection transaction
        let state = currentState connection transaction head

        if not (Decide.due state) then
            failwith "a model attempt can open only when the semantic state is due"

        if attempt.basedOn <> SemanticSeq head then
            failwith "model attempt does not match the current semantic head"

        if blockingEffectCount connection transaction <> 0L then
            failwith "a model attempt cannot overtake a blocking tool effect"

        use openAttempt = connection.CreateCommand()
        openAttempt.Transaction <- transaction
        openAttempt.CommandText <- "SELECT COUNT(*) FROM model_attempts WHERE status='Open';"

        if Convert.ToInt64(openAttempt.ExecuteScalar()) <> 0L then
            failwith "the current semantic step already has an open model attempt"

        use sameFrontier = connection.CreateCommand()
        sameFrontier.Transaction <- transaction
        sameFrontier.CommandText <- "SELECT COUNT(*) FROM model_attempts WHERE based_on=@based_on;"
        parameter sameFrontier "@based_on" (sequenceValue attempt.basedOn)

        if Convert.ToInt64(sameFrontier.ExecuteScalar()) <> 0L then
            failwith "the current semantic step already has a physical model attempt"

        requireModelActivation connection transaction attempt

        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "INSERT INTO model_attempts(id, based_on, status, attempt_json) VALUES (@id, @based_on, 'Open', @attempt);"

        parameter command "@id" attempt.id
        parameter command "@based_on" (sequenceValue attempt.basedOn)
        parameter command "@attempt" (Json.serialize (storedModelAttempt attempt))
        command.ExecuteNonQuery() |> ignore
        transaction.Commit()

    let private readModelAttempt
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (id: string)
        : ModelAttempt option =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT id, based_on, status, error, reply_seq, attempt_json FROM model_attempts WHERE id=@id;"

        parameter command "@id" id
        use reader = command.ExecuteReader()

        if reader.Read() then
            Some(readModelAttemptRow reader)
        else
            None

    let private readAcceptedModelAttemptForReply
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (replySequence: SemanticSeq)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT id, based_on, status, error, reply_seq, attempt_json FROM model_attempts WHERE reply_seq=@reply_seq AND status='Accepted';"

        parameter command "@reply_seq" (sequenceValue replySequence)
        use reader = command.ExecuteReader()

        if reader.Read() then
            readModelAttemptRow reader
        else
            failwithf "semantic reply %d has no accepted model attempt" (sequenceValue replySequence)

    let private updateModelAttempt
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: ModelAttempt)
        =
        validateModelAttemptShape attempt
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        let status, error, replySequence = modelProgressColumns attempt.progress

        command.CommandText <-
            "UPDATE model_attempts SET status=@status, error=@error, reply_seq=@reply_seq WHERE id=@id;"

        parameter command "@status" status

        parameter command "@error" (error |> Option.map box |> Option.defaultValue DBNull.Value)

        parameter
            command
            "@reply_seq"
            (replySequence
             |> Option.map (sequenceValue >> box)
             |> Option.defaultValue DBNull.Value)

        parameter command "@id" attempt.id
        let updated = command.ExecuteNonQuery()

        if updated <> 1 then
            failwithf "model attempt %s transition did not update exactly one row" attempt.id

    let failModelAttempt (dir: string) (id: string) (error: string) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()

        match readModelAttempt connection transaction id with
        | Some({ progress = ModelAttemptProgress.Open } as attempt) ->
            updateModelAttempt
                connection
                transaction
                { attempt with
                    progress = ModelAttemptProgress.Failed error }
        | Some _ -> failwithf "model attempt %s is not open" id
        | None -> failwithf "unknown model attempt %s" id

        transaction.Commit()

    let applyRecoveryRepairs
        (dir: string)
        (expectedIdentity: Guid)
        (expectedState: State)
        (openAttemptId: string option)
        (repairSnapshot: bool)
        =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()

        let actualIdentity = readStoreIdentityInTransaction connection transaction

        if actualIdentity <> expectedIdentity then
            invalidOp (sprintf "recovery facts belong to store '%O', not '%O'" expectedIdentity actualIdentity)

        let actualHead = SemanticSeq(currentHead connection transaction)

        if actualHead <> expectedState.head then
            invalidOp (
                sprintf "recovery facts are stale at semantic head %A; current head is %A" expectedState.head actualHead
            )

        match openAttemptId with
        | Some id ->
            match readModelAttempt connection transaction id with
            | Some({ progress = ModelAttemptProgress.Open } as attempt) when attempt.basedOn = expectedState.head ->
                updateModelAttempt
                    connection
                    transaction
                    { attempt with
                        progress = ModelAttemptProgress.Interrupted "process interrupted" }
            | Some _ -> failwithf "model attempt %s is not the open attempt at the recovered frontier" id
            | None -> failwithf "unknown model attempt %s" id
        | None -> ()

        if repairSnapshot then
            writeSnapshot connection transaction expectedState.head expectedState

        transaction.Commit()

    let acceptModelReply
        (dir: string)
        (attemptId: string)
        (timestamp: int64)
        (parts: ReplyPart list)
        (state: State)
        (artifact: string option)
        : SemanticSeq =
        let event = Reply parts

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()

        let attempt =
            match readModelAttempt connection transaction attemptId with
            | Some({ progress = ModelAttemptProgress.Open } as attempt) -> attempt
            | Some _ -> failwithf "model attempt %s is not open" attemptId
            | None -> failwithf "unknown model attempt %s" attemptId

        artifact
        |> Option.iter (fun value ->
            if Utf8.byteCount value > attempt.admissionCapacityUnits then
                invalidOp "provider artifact exceeds the admission capacity recorded by its model attempt")

        requireNoBlockingEffect connection transaction

        use catalogCommand = connection.CreateCommand()
        catalogCommand.Transaction <- transaction
        catalogCommand.CommandText <- "SELECT catalog_json FROM catalog_revisions WHERE revision=@revision;"
        parameter catalogCommand "@revision" (catalogRevisionValue attempt.toolActivation.catalogRevision)

        let catalog =
            match catalogCommand.ExecuteScalar() with
            | null -> failwith "the model attempt references an unknown catalog"
            | json -> Json.deserialize<ToolCatalogView> (unbox<string> json)

        let offeredContracts = catalog.tools |> List.map _.contract |> Set.ofList
        let headValue = currentHead connection transaction
        let head = SemanticSeq headValue

        if head <> attempt.basedOn then
            failwith "model reply attempt head is no longer current"

        let replySequence = SemanticSeq(nextSequenceValue headValue)

        ReplyPart.calls replySequence parts
        |> List.iter (fun call ->
            if not (Set.contains call.contract offeredContracts) then
                failwith "reply called a contract absent from its recorded catalog")

        let sequence = insertSemantic connection transaction timestamp event state

        updateModelAttempt
            connection
            transaction
            { attempt with
                progress = ModelAttemptProgress.Accepted sequence }

        match artifact with
        | Some value ->
            let artifactDigest = Digest(digest value)

            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "INSERT INTO provider_artifacts(reply_seq, artifact_digest, artifact_utf8_bytes, artifact) VALUES (@seq, @digest, @utf8_bytes, @artifact);"

            parameter command "@seq" (sequenceValue sequence)
            parameter command "@digest" (digestValue artifactDigest)
            parameter command "@utf8_bytes" (Utf8.byteCount value)
            parameter command "@artifact" (Utf8.encode value)
            command.ExecuteNonQuery() |> ignore
        | None -> ()

        // Delivery text derives from the committed reply whenever it is read; only the pending cursor is stored.
        // A reply that renders to nothing expressed owes no delivery.
        if renderedReplyText parts <> "" then
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- "INSERT INTO deliveries(seq, status) VALUES (@seq, 'Pending');"
            parameter command "@seq" (sequenceValue sequence)
            command.ExecuteNonQuery() |> ignore

        writeSnapshot connection transaction sequence state
        transaction.Commit()
        sequence

    let private readModelActivationFactsInTransaction (connection: SqliteConnection) (transaction: SqliteTransaction) =
        let readRows (sql: string) (add: SqliteDataReader -> unit) =
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- sql
            use reader = command.ExecuteReader()

            while reader.Read() do
                add reader

        let authorityRevisions = Collections.Generic.HashSet<AuthorityRevision>()
        let catalogRevisions = Collections.Generic.HashSet<CatalogRevision>()

        let bindingSets =
            Collections.Generic.HashSet<Digest * CatalogRevision * AuthorityRevision>()

        readRows "SELECT revision FROM authority_revisions;" (fun reader ->
            authorityRevisions.Add(AuthorityRevision(reader.GetString 0)) |> ignore)

        readRows "SELECT revision FROM catalog_revisions;" (fun reader ->
            catalogRevisions.Add(CatalogRevision(reader.GetString 0)) |> ignore)

        readRows "SELECT revision, catalog_revision, authority_revision FROM binding_sets;" (fun reader ->
            bindingSets.Add(
                Digest(reader.GetString 0),
                CatalogRevision(reader.GetString 1),
                AuthorityRevision(reader.GetString 2)
            )
            |> ignore)

        { authorityRevisions = authorityRevisions
          catalogRevisions = catalogRevisions
          bindingSets = bindingSets }

    let private validateModelActivation (facts: ModelActivationFacts) (attempt: ModelAttempt) =
        if not (facts.authorityRevisions.Contains attempt.binding.authorityRevision) then
            failwithf
                "unknown authority_revisions revision %s"
                (authorityRevisionValue attempt.binding.authorityRevision)

        if not (facts.authorityRevisions.Contains attempt.toolActivation.authorityRevision) then
            failwithf
                "unknown authority_revisions revision %s"
                (authorityRevisionValue attempt.toolActivation.authorityRevision)

        if not (facts.catalogRevisions.Contains attempt.toolActivation.catalogRevision) then
            failwithf
                "unknown catalog_revisions revision %s"
                (catalogRevisionValue attempt.toolActivation.catalogRevision)

        if
            not (
                facts.bindingSets.Contains(
                    attempt.toolActivation.bindingSetDigest,
                    attempt.toolActivation.catalogRevision,
                    attempt.toolActivation.authorityRevision
                )
            )
        then
            failwith "unknown or inconsistent tool binding set"

    let private validateModelAttempts (facts: ModelActivationFacts) (attempts: ModelAttempt list) =
        attempts |> List.iter (validateModelActivation facts)

    // One transaction-local activation snapshot validates the page; per-attempt validation performs no IO.
    let readModelAttemptsPageAfter (dir: string) (after: SemanticSeq option) (limit: int) : ModelAttempt list =
        if limit < 1 || limit > 256 then
            invalidArg (nameof limit) "model-attempt page size must be between 1 and 256"

        after
        |> Option.iter (fun (SemanticSeq sequence) ->
            if sequence < 0L then
                invalidArg (nameof after) "model-attempt cursor cannot be negative")

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            match after with
            | Some frontier ->
                parameter command "@after" (sequenceValue frontier)
                "SELECT id, based_on, status, error, reply_seq, attempt_json FROM model_attempts WHERE based_on > @after ORDER BY based_on LIMIT @limit;"
            | None ->
                "SELECT id, based_on, status, error, reply_seq, attempt_json FROM model_attempts ORDER BY based_on LIMIT @limit;"

        parameter command "@limit" limit
        use reader = command.ExecuteReader()
        let attempts = ResizeArray<ModelAttempt>()

        while reader.Read() do
            attempts.Add(readModelAttemptRow reader)

        reader.Close()
        let page = List.ofSeq attempts

        if not (List.isEmpty page) then
            let facts = readModelActivationFactsInTransaction connection transaction
            validateModelAttempts facts page

        transaction.Commit()
        page

    let tryReadEffectAttempt (dir: string) (callId: ToolCallId) : EffectAttempt option =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        let attempt = readEffectAttempt connection transaction callId
        transaction.Commit()
        attempt

    let private requireEffectCallLineage
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: EffectAttempt)
        =
        let (ToolCallId(SemanticSeq replySequence, _)) = attempt.call.id
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT event_json FROM semantic_events WHERE seq=@seq;"
        parameter command "@seq" replySequence

        match command.ExecuteScalar() with
        | null -> failwith "effect attempt references a missing semantic reply"
        | json ->
            match Json.deserialize<Event> (unbox<string> json) with
            | Reply parts ->
                let accepted =
                    readAcceptedModelAttemptForReply connection transaction (SemanticSeq replySequence)

                if accepted.toolActivation.catalogRevision <> attempt.activation.catalogRevision then
                    failwith "effect attempt catalog does not match its semantic reply"

                if
                    accepted.toolActivation.authorityRevision
                    <> attempt.activation.authorityRevision
                then
                    failwith "effect attempt authority does not match its accepted model attempt"

                if accepted.toolActivation.bindingSetDigest <> attempt.activation.bindingSetDigest then
                    failwith "effect attempt binding set does not match its accepted model attempt"

                let exactCall =
                    ReplyPart.calls (SemanticSeq replySequence) parts |> List.contains attempt.call

                if not exactCall then
                    failwith "effect attempt does not match a call in its semantic reply"
            | _ -> failwith "effect attempt call id does not identify a semantic reply"

    let private boundImplementation
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (bindingSetDigest: Digest)
        (contract: ToolContractRef)
        =
        let (Digest contractDigest) = contract.contractDigest
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT implementation_digest FROM catalog_bindings WHERE binding_revision=@revision AND contract_digest=@contract;"

        parameter command "@revision" (digestValue bindingSetDigest)
        parameter command "@contract" contractDigest

        match command.ExecuteScalar() with
        | null -> failwith "binding set has no implementation for an accepted tool contract"
        | digest -> Digest(unbox<string> digest)

    let private requiredEffectImplementation
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: EffectAttempt)
        =
        requireRevision
            connection
            transaction
            "authority_revisions"
            (authorityRevisionValue attempt.activation.authorityRevision)

        requireRevision
            connection
            transaction
            "catalog_revisions"
            (catalogRevisionValue attempt.activation.catalogRevision)

        requireBindingSet connection transaction attempt.activation

        boundImplementation connection transaction attempt.activation.bindingSetDigest attempt.call.contract

    let private requireEffectLineage
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: EffectAttempt)
        =
        let head = currentHead connection transaction
        let state = currentState connection transaction head

        match state.phase with
        | ToolsDue(pending, _) when pending = attempt.call -> ()
        | _ -> failwith "effect attempt does not match the authoritative pending call"

        requireEffectCallLineage connection transaction attempt

    let readCallActivation (dir: string) (ToolCallId(SemanticSeq replySequence, _) as callId) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT event_json FROM semantic_events WHERE seq=@seq;"
        parameter command "@seq" replySequence

        match command.ExecuteScalar() with
        | null -> failwith "tool call references a missing semantic reply"
        | json ->
            match Json.deserialize<Event> (unbox<string> json) with
            | Reply parts when
                ReplyPart.calls (SemanticSeq replySequence) parts
                |> List.exists (fun call -> call.id = callId)
                ->
                let attempt =
                    readAcceptedModelAttemptForReply connection transaction (SemanticSeq replySequence)

                attempt.toolActivation
            | _ -> failwith "tool call does not belong to its semantic reply"

    let openEffectAttempt (dir: string) (attempt: EffectAttempt) : EffectAttemptOpenResult =
        if attempt.progress <> EffectAttemptProgress.Open then
            invalidArg "attempt" "a new effect attempt must have no outcome and no proof of quiescence"

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        requireEffectLineage connection transaction attempt

        match readEffectAttempt connection transaction attempt.call.id with
        | None ->
            if blockingEffectCount connection transaction <> 0L then
                failwith "a tool effect cannot overtake another blocking effect"

            let expected = requiredEffectImplementation connection transaction attempt

            match expected with
            | digest when digest <> attempt.implementationDigest ->
                transaction.Commit()
                EffectBindingChanged(digest, attempt.implementationDigest)
            | _ ->
                use insert = connection.CreateCommand()
                insert.Transaction <- transaction

                let replySequence, index = effectCoordinates attempt.call.id

                insert.CommandText <-
                    "INSERT INTO effect_attempts(reply_seq, call_index, status, attempt_json) VALUES (@reply_seq, @call_index, 'Open', @attempt);"

                parameter insert "@reply_seq" replySequence
                parameter insert "@call_index" index
                parameter insert "@attempt" (Json.serialize (storedEffectAttempt attempt))
                insert.ExecuteNonQuery() |> ignore
                transaction.Commit()
                EffectAttemptOpened
        | Some existing ->
            if existing <> attempt then
                failwith "effect call id was reused with a different attempt record"

            if blockingEffectCount connection transaction <> 1L then
                failwith "an existing effect attempt cannot coexist with another blocking effect"

            transaction.Commit()
            EffectAttemptExists existing

    let private readBlockingEffectAttemptsInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        : EffectAttempt list =
        // The effect_attempts_one_blocking index guarantees at most one Open|Barrier row.
        let rows =
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT e.reply_seq, e.call_index, e.status, e.outcome_seq, e.attempt_json, s.event_json FROM effect_attempts e LEFT JOIN semantic_events s ON s.seq=e.outcome_seq WHERE e.status IN ('Open','Barrier') ORDER BY e.reply_seq, e.call_index;"

            use reader = command.ExecuteReader()
            let parsed = ResizeArray<EffectAttempt>()

            while reader.Read() do
                parsed.Add(readEffectAttemptRow reader)

            List.ofSeq parsed

        let head = SemanticSeq(currentHead connection transaction)

        for attempt in rows do
            match attempt.progress with
            | EffectAttemptProgress.Barrier(outcomeSequence, _) when outcomeSequence <> head ->
                failwithf "effect barrier %s was overtaken by later semantic work" (callIdText attempt.call.id)
            | EffectAttemptProgress.Open
            | EffectAttemptProgress.Barrier _ -> ()
            | EffectAttemptProgress.Closed _ ->
                invalidOp (sprintf "closed effect attempt %s was selected as blocking" (callIdText attempt.call.id))

            requireEffectCallLineage connection transaction attempt

            let expected = requiredEffectImplementation connection transaction attempt

            if expected <> attempt.implementationDigest then
                failwithf "effect attempt %s implementation does not match its binding set" (callIdText attempt.call.id)

        rows

    let readBlockingEffectAttempts (dir: string) : EffectAttempt list =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        let rows = readBlockingEffectAttemptsInTransaction connection transaction

        transaction.Commit()
        rows

    let completeEffect
        (dir: string)
        (timestamp: int64)
        (callId: ToolCallId)
        (observation: EffectObservation)
        (state: State)
        : SemanticSeq =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()

        let attempt =
            readEffectAttempt connection transaction callId
            |> Option.defaultWith (fun () -> failwithf "unknown effect attempt %s" (callIdText callId))

        match attempt.progress with
        | EffectAttemptProgress.Open -> ()
        | EffectAttemptProgress.Barrier _
        | EffectAttemptProgress.Closed _ ->
            failwithf "effect attempt %s already has a semantic outcome" (callIdText callId)

        if blockingEffectCount connection transaction <> 1L then
            failwithf "effect attempt %s is not the sole blocking effect" (callIdText callId)

        let outcome = EffectObservation.outcome observation

        let sequence =
            insertSemantic connection transaction timestamp (ToolResolved(callId, outcome)) state

        let status =
            if EffectObservation.retainsBarrier observation then
                "Barrier"
            else
                "Closed"

        let replySequence, index = effectCoordinates callId

        use update = connection.CreateCommand()
        update.Transaction <- transaction

        update.CommandText <-
            "UPDATE effect_attempts SET status=@status, outcome_seq=@outcome_seq WHERE reply_seq=@reply_seq AND call_index=@call_index;"

        parameter update "@status" status
        parameter update "@outcome_seq" (sequenceValue sequence)
        parameter update "@reply_seq" replySequence
        parameter update "@call_index" index
        let updated = update.ExecuteNonQuery()

        if updated <> 1 then
            failwithf "effect attempt %s completion did not update exactly one row" (callIdText callId)

        writeSnapshot connection transaction sequence state
        transaction.Commit()
        sequence

    let clearEffectBarrier (dir: string) (callId: ToolCallId) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()

        let attempt =
            readEffectAttempt connection transaction callId
            |> Option.defaultWith (fun () -> failwithf "unknown effect attempt %s" (callIdText callId))

        match attempt.progress with
        | EffectAttemptProgress.Barrier _ ->
            let replySequence, index = effectCoordinates callId

            use update = connection.CreateCommand()
            update.Transaction <- transaction

            update.CommandText <-
                "UPDATE effect_attempts SET status='Closed' WHERE reply_seq=@reply_seq AND call_index=@call_index;"

            parameter update "@reply_seq" replySequence
            parameter update "@call_index" index
            let updated = update.ExecuteNonQuery()

            if updated <> 1 then
                failwithf "effect attempt %s closure did not update exactly one row" (callIdText callId)

            transaction.Commit()
        | EffectAttemptProgress.Closed _ -> transaction.Commit()
        | EffectAttemptProgress.Open ->
            failwithf "effect attempt %s has no semantic outcome to close" (callIdText callId)

    let private parseProviderArtifactMetadata
        storedId
        storedBasedOn
        storedStatus
        storedError
        storedReplySequence
        attemptJson
        artifactDigest
        artifactUtf8Bytes
        =
        let attempt =
            parseModelAttempt storedId storedBasedOn storedStatus storedError (Some storedReplySequence) attemptJson

        match attempt.progress with
        | ModelAttemptProgress.Accepted replySequence when replySequence = storedReplySequence -> ()
        | _ ->
            failwithf "provider artifact at reply %d has no accepted model lineage" (sequenceValue storedReplySequence)

        if artifactUtf8Bytes < 0L || artifactUtf8Bytes > int64 Int32.MaxValue then
            failwith "provider artifact has invalid UTF-8 byte metadata"

        if String.IsNullOrWhiteSpace artifactDigest then
            failwith "provider artifact has a blank digest"

        { replySeq = storedReplySequence
          basedOn = attempt.basedOn
          frameDigest = attempt.frameDigest
          model = attempt.binding.identity
          provider = attempt.binding.provider
          endpoint = attempt.binding.endpoint
          credentialPrincipal = attempt.binding.credentialPrincipal
          authorityRevision = attempt.binding.authorityRevision
          catalogRevision = attempt.toolActivation.catalogRevision
          artifactDigest = Digest artifactDigest
          artifactUtf8Bytes = artifactUtf8Bytes }

    let private readProviderArtifactMetadataRow (reader: SqliteDataReader) =
        if
            reader.IsDBNull 0
            || reader.IsDBNull 1
            || reader.IsDBNull 2
            || reader.IsDBNull 3
            || reader.IsDBNull 4
            || reader.IsDBNull 6
            || reader.IsDBNull 7
        then
            failwith "provider artifact has no model attempt"

        parseProviderArtifactMetadata
            (reader.GetString 2)
            (reader.GetInt64 3)
            (reader.GetString 4)
            (if reader.IsDBNull 5 then None else Some(reader.GetString 5))
            (SemanticSeq(reader.GetInt64 6))
            (reader.GetString 7)
            (reader.GetString 0)
            (reader.GetInt64 1)

    let private materializeProviderArtifact (metadata: ProviderArtifactMetadata) (artifact: string) : ProviderArtifact =
        if int64 (Utf8.byteCount artifact) <> metadata.artifactUtf8Bytes then
            failwith "provider artifact UTF-8 byte length mismatch"

        if metadata.artifactDigest <> Digest(digest artifact) then
            failwith "provider artifact digest mismatch"

        { replySeq = metadata.replySeq
          basedOn = metadata.basedOn
          frameDigest = metadata.frameDigest
          model = metadata.model
          provider = metadata.provider
          endpoint = metadata.endpoint
          credentialPrincipal = metadata.credentialPrincipal
          authorityRevision = metadata.authorityRevision
          catalogRevision = metadata.catalogRevision
          artifactDigest = metadata.artifactDigest
          artifact = artifact }

    let private materializeProviderArtifactBytes metadata (bytes: byte[]) =
        let artifact =
            try
                Utf8.decode bytes
            with :? System.Text.DecoderFallbackException as error ->
                raise (InvalidDataException("provider artifact payload is not valid UTF-8", error))

        materializeProviderArtifact metadata artifact

    let private readProviderArtifactRow (reader: SqliteDataReader) =
        let metadata = readProviderArtifactMetadataRow reader

        if reader.IsDBNull 8 then
            failwith "provider artifact payload is missing"

        materializeProviderArtifactBytes metadata (reader.GetFieldValue<byte[]> 8)

    let private readProviderArtifactPayload (connection: SqliteConnection) metadata =
        use command = connection.CreateCommand()
        // Persist and slice the payload as UTF-8 bytes. The extra byte makes corrupt length metadata visible without
        // materializing an unbounded value; strict decoding happens only after the bounded read.
        command.CommandText <-
            "SELECT substr(CAST(artifact AS BLOB), 1, artifact_utf8_bytes + 1) FROM provider_artifacts WHERE reply_seq=@seq;"

        parameter command "@seq" (sequenceValue metadata.replySeq)
        use reader = command.ExecuteReader()

        if not (reader.Read()) || reader.IsDBNull 0 then
            failwithf "provider artifact payload at reply %d is missing" (sequenceValue metadata.replySeq)

        materializeProviderArtifactBytes metadata (reader.GetFieldValue<byte[]> 0)

    let tryReadProviderArtifact (dir: string) (replySeq: SemanticSeq) : ProviderArtifact option =
        use connection = openConnection dir
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT p.artifact_digest, p.artifact_utf8_bytes, m.id, m.based_on, m.status, m.error, m.reply_seq, m.attempt_json, substr(CAST(p.artifact AS BLOB), 1, p.artifact_utf8_bytes + 1) FROM provider_artifacts p LEFT JOIN model_attempts m ON m.reply_seq=p.reply_seq WHERE p.reply_seq=@seq;"

        parameter command "@seq" (sequenceValue replySeq)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            Some(readProviderArtifactRow reader)

    let providerArtifactsExist (dir: string) =
        use connection = openConnection dir

        Convert.ToInt64(scalar connection "SELECT EXISTS(SELECT 1 FROM provider_artifacts);")
        <> 0L

    let scanProviderArtifactsBefore
        (dir: string)
        (before: SemanticSeq option)
        (maxRecords: int)
        (maxUtf8Bytes: int64)
        : BoundedStoredScan<ProviderArtifact> =
        before
        |> Option.iter (fun (SemanticSeq sequence) ->
            if sequence < 1L then
                invalidArg (nameof before) "provider artifact cursor must be positive")

        // Validate before constructing maxRecords + 1 for the metadata look-ahead.
        validateStoredScanBounds maxRecords maxUtf8Bytes

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()

        let sourceExists =
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- "SELECT EXISTS(SELECT 1 FROM provider_artifacts);"
            Convert.ToInt64(command.ExecuteScalar()) <> 0L

        let candidates =
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                match before with
                | Some sequence ->
                    parameter command "@before" (sequenceValue sequence)

                    "SELECT p.reply_seq, p.artifact_utf8_bytes, octet_length(p.artifact_digest), octet_length(m.id), octet_length(m.status), coalesce(octet_length(m.error), 0), octet_length(m.attempt_json) FROM provider_artifacts p LEFT JOIN model_attempts m ON m.reply_seq=p.reply_seq WHERE p.reply_seq < @before ORDER BY p.reply_seq DESC LIMIT @limit;"
                | None ->
                    "SELECT p.reply_seq, p.artifact_utf8_bytes, octet_length(p.artifact_digest), octet_length(m.id), octet_length(m.status), coalesce(octet_length(m.error), 0), octet_length(m.attempt_json) FROM provider_artifacts p LEFT JOIN model_attempts m ON m.reply_seq=p.reply_seq ORDER BY p.reply_seq DESC LIMIT @limit;"

            parameter command "@limit" (maxRecords + 1)
            use reader = command.ExecuteReader()
            let values = ResizeArray<StoredValueSize>()

            while reader.Read() do
                let mutable utf8Bytes = 0L

                for index in 1..6 do
                    if reader.IsDBNull index then
                        failwith "provider artifact has incomplete model-attempt lineage"

                    utf8Bytes <- addStoredSize utf8Bytes (reader.GetInt64 index)

                values.Add
                    { sequence = SemanticSeq(reader.GetInt64 0)
                      utf8Bytes = utf8Bytes }

            List.ofSeq values

        let selected, materializedUtf8Bytes, nextBefore =
            boundedStoredPrefix maxRecords maxUtf8Bytes candidates

        let records =
            match selected with
            | [] -> []
            | _ ->
                let newest = selected.Head.sequence
                let oldest = (List.last selected).sequence
                use command = connection.CreateCommand()
                command.Transaction <- transaction

                command.CommandText <-
                    "SELECT p.artifact_digest, p.artifact_utf8_bytes, m.id, m.based_on, m.status, m.error, m.reply_seq, m.attempt_json, substr(CAST(p.artifact AS BLOB), 1, p.artifact_utf8_bytes + 1) FROM provider_artifacts p LEFT JOIN model_attempts m ON m.reply_seq=p.reply_seq WHERE p.reply_seq <= @newest AND p.reply_seq >= @oldest ORDER BY p.reply_seq DESC;"

                parameter command "@newest" (sequenceValue newest)
                parameter command "@oldest" (sequenceValue oldest)
                use reader = command.ExecuteReader()
                let values = ResizeArray<ProviderArtifact>()

                while reader.Read() do
                    values.Add(readProviderArtifactRow reader)

                let values: ProviderArtifact list = List.ofSeq values

                if
                    List.map (fun (value: ProviderArtifact) -> value.replySeq) values
                    <> List.map _.sequence selected
                then
                    failwith "provider artifact scan changed between metadata selection and payload materialization"

                values

        transaction.Commit()

        { records = records
          materializedUtf8Bytes = materializedUtf8Bytes
          sourceExists = sourceExists
          nextBefore = nextBefore }

    // Read payload-free lineage and length metadata before touching payloads. A frame can retain only a newest
    // complete-group suffix, so the first compatible artifact that crosses the aggregate capacity is an exact cutoff:
    // Core measures its recorded length, and neither that group nor an older one can be rendered without the payload.
    let readProviderArtifactWindow
        (dir: string)
        (first: SemanticSeq)
        (maxArtifactUtf8Bytes: int64)
        (binding: ModelBinding)
        (providerAuthorityRevision: AuthorityRevision)
        (catalogRevision: CatalogRevision)
        : ProviderArtifactWindow =
        let (SemanticSeq firstSequence) = first

        if firstSequence < 1L then
            invalidArg (nameof first) "the first provider artifact sequence must be positive"

        if maxArtifactUtf8Bytes < 0L || maxArtifactUtf8Bytes > int64 Int32.MaxValue then
            invalidArg
                (nameof maxArtifactUtf8Bytes)
                "the provider artifact UTF-8 byte budget is outside the frame capacity"

        use connection = openConnection dir

        let compatible (artifact: ProviderArtifactMetadata) =
            artifact.model = binding.identity
            && artifact.provider = binding.provider
            && artifact.endpoint = binding.endpoint
            && artifact.credentialPrincipal = binding.credentialPrincipal
            && artifact.authorityRevision = providerAuthorityRevision
            && artifact.catalogRevision = catalogRevision

        let selected, cutoff =
            use command = connection.CreateCommand()

            command.CommandText <-
                "SELECT p.artifact_digest, p.artifact_utf8_bytes, m.id, m.based_on, m.status, m.error, m.reply_seq, m.attempt_json FROM provider_artifacts p LEFT JOIN model_attempts m ON m.reply_seq=p.reply_seq WHERE p.reply_seq >= @first ORDER BY p.reply_seq DESC;"

            parameter command "@first" firstSequence
            use reader = command.ExecuteReader()

            let rec scan remaining selectedReversed =
                if not (reader.Read()) then
                    List.rev selectedReversed, None
                else
                    let artifact = readProviderArtifactMetadataRow reader

                    if not (compatible artifact) then
                        scan remaining selectedReversed
                    else
                        // Empty artifacts still occupy a map entry and have non-zero canonical frame measure.
                        let measuredBytes = max 1L artifact.artifactUtf8Bytes

                        if measuredBytes > remaining then
                            List.rev selectedReversed, Some(artifact.replySeq, artifact.artifactUtf8Bytes)
                        else
                            scan (remaining - measuredBytes) (artifact :: selectedReversed)

            scan maxArtifactUtf8Bytes []

        { availableNewestFirst = selected |> List.map (readProviderArtifactPayload connection)
          cutoff = cutoff }

    let private pendingDeliveriesInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        : PendingDelivery list =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT m.id, m.based_on, m.status, m.error, m.reply_seq, m.attempt_json, d.seq, s.event_json FROM deliveries d LEFT JOIN semantic_events s ON s.seq=d.seq LEFT JOIN model_attempts m ON m.reply_seq=d.seq AND m.status='Accepted' WHERE d.status='Pending' ORDER BY d.seq;"

        use reader = command.ExecuteReader()
        let rows = ResizeArray<SemanticSeq * string option * ModelAttempt option>()

        while reader.Read() do
            rows.Add(
                SemanticSeq(reader.GetInt64 6),
                (if reader.IsDBNull 7 then None else Some(reader.GetString 7)),
                (if reader.IsDBNull 0 then
                     None
                 else
                     Some(readModelAttemptRow reader))
            )

        reader.Close()

        rows
        |> Seq.map (fun (sequence, eventJson, acceptedAttempt) ->
            match eventJson |> Option.map Json.deserialize<Event> with
            | Some(Reply parts) when acceptedAttempt.IsSome ->
                match renderedReplyText parts with
                | "" -> failwithf "pending delivery at %A does not match its semantic reply" sequence
                | text -> { sequence = sequence; text = text }
            | Some(Reply _) -> failwithf "semantic reply %d has no accepted model attempt" (sequenceValue sequence)
            | _ -> failwithf "pending delivery at %A does not reference a semantic reply" sequence)
        |> List.ofSeq

    let pendingDeliveries (dir: string) : PendingDelivery list =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        let rows = pendingDeliveriesInTransaction connection transaction
        transaction.Commit()
        rows

    let internal readRecoveryFacts (dir: string) : RecoveryFacts =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        requireGenesis connection transaction
        let storeIdentity = readStoreIdentityInTransaction connection transaction
        let snapshot = readSnapshotInTransaction connection transaction
        let blockingEffects = readBlockingEffectAttemptsInTransaction connection transaction
        let pending = pendingDeliveriesInTransaction connection transaction
        transaction.Commit()

        { storeIdentity = storeIdentity
          snapshot = snapshot
          blockingEffects = blockingEffects
          pendingDeliveries = pending }

    let markDelivered (dir: string) (sequence: SemanticSeq) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "UPDATE deliveries SET status='Delivered' WHERE seq=@seq AND status='Pending';"
        parameter command "@seq" (sequenceValue sequence)
        let updated = command.ExecuteNonQuery()

        if updated <> 1 then
            failwithf "delivery at %A is not pending" sequence

        transaction.Commit()

    let armWake (dir: string) (Instant milliseconds) =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "INSERT OR IGNORE INTO wakes(ms) VALUES (@ms);"
        parameter command "@ms" milliseconds
        command.ExecuteNonQuery() |> ignore

    let readWakes (dir: string) : Instant list =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT ms FROM wakes ORDER BY ms;"
        use reader = command.ExecuteReader()
        let wakes = ResizeArray<Instant>()

        while reader.Read() do
            wakes.Add(Instant(reader.GetInt64 0))

        List.ofSeq wakes

    let replaceWakes (dir: string) (wakes: Instant list) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "DELETE FROM wakes;"
        command.ExecuteNonQuery() |> ignore

        command.CommandText <- "INSERT INTO wakes(ms) VALUES (@ms);"

        for Instant milliseconds in wakes |> Set.ofList do
            command.Parameters.Clear()
            parameter command "@ms" milliseconds
            command.ExecuteNonQuery() |> ignore

        transaction.Commit()

    let disarmWake (dir: string) (Instant milliseconds) =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "DELETE FROM wakes WHERE ms=@ms;"
        parameter command "@ms" milliseconds
        command.ExecuteNonQuery() |> ignore
