namespace Galatea.Runtime

open System
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Core
open Microsoft.Data.Sqlite

module Store =

    type private StoredProviderArtifact =
        { artifactDigest: Digest
          artifact: string }

    let statePath (dir: string) = Path.Combine(dir, "state.sqlite")

    let private sequenceValue (SemanticSeq sequence) = sequence
    let private authorityRevisionValue (AuthorityRevision revision) = revision
    let private catalogRevisionValue (CatalogRevision revision) = revision
    let private digestValue (Digest value) = value

    let private callIdText (ToolCallId(SemanticSeq sequence, index)) = sprintf "%d:%d" sequence index

    let private openConnection (dir: string) =
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- statePath dir
        builder.Mode <- SqliteOpenMode.ReadWriteCreate
        builder.Pooling <- false
        let connection = new SqliteConnection(builder.ToString())
        connection.Open()

        use command = connection.CreateCommand()
        command.CommandText <- "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;"
        command.ExecuteNonQuery() |> ignore
        connection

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

        execute
            connection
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
                state_json TEXT NOT NULL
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
                status TEXT NOT NULL CHECK (status IN ('Open','Accepted','Failed','Interrupted')),
                reply_seq INTEGER UNIQUE REFERENCES semantic_events(seq),
                attempt_json TEXT NOT NULL,
                CHECK ((status = 'Accepted' AND reply_seq IS NOT NULL) OR (status <> 'Accepted' AND reply_seq IS NULL))
            );
            CREATE TABLE effect_attempts (
                call_id TEXT NOT NULL PRIMARY KEY,
                status TEXT NOT NULL CHECK (status IN ('Open','Barrier','Closed')),
                outcome_seq INTEGER UNIQUE REFERENCES semantic_events(seq),
                attempt_json TEXT NOT NULL,
                CHECK ((status = 'Open' AND outcome_seq IS NULL) OR (status <> 'Open' AND outcome_seq IS NOT NULL))
            );
            CREATE TABLE deliveries (
                seq INTEGER NOT NULL PRIMARY KEY REFERENCES semantic_events(seq),
                text TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('Pending','Delivered'))
            );
            CREATE TABLE provider_artifacts (
                reply_seq INTEGER NOT NULL PRIMARY KEY REFERENCES semantic_events(seq),
                artifact_json TEXT NOT NULL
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

    let private tableNames (connection: SqliteConnection) =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT name FROM sqlite_master WHERE type='table';"
        use reader = command.ExecuteReader()
        let names = ResizeArray<string>()

        while reader.Read() do
            names.Add(reader.GetString 0)

        Set.ofSeq names

    let private validateSchema (connection: SqliteConnection) =
        let present = tableNames connection

        if not (Set.isSubset requiredTables present) then
            let missing = Set.difference requiredTables present |> String.concat ", "
            failwithf "state.sqlite uses an unsupported development schema (missing: %s); choose a new store" missing

        let version =
            scalar connection "SELECT value FROM metadata WHERE key='schema_version';"

        if not (obj.Equals(version, "1")) then
            failwithf "state.sqlite schema_version %O is unsupported" version

    let init (dir: string) =
        Directory.CreateDirectory dir |> ignore
        let creating = not (File.Exists(statePath dir))
        use connection = openConnection dir

        if creating then
            ensureSchema connection
        else
            validateSchema connection

        for child in [ "memory"; "blobs"; "logs" ] do
            Directory.CreateDirectory(Path.Combine(dir, child)) |> ignore

    let schemaVersion (dir: string) =
        use connection = openConnection dir
        validateSchema connection

        scalar connection "SELECT value FROM metadata WHERE key='schema_version';" :?> string
        |> int

    let acquireLock (dir: string) : IDisposable option =
        Directory.CreateDirectory dir |> ignore

        try
            Some(new FileStream(Path.Combine(dir, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        with _ ->
            None

    let private digest (text: string) =
        SHA256.HashData(Encoding.UTF8.GetBytes text)
        |> Array.map (fun (value: byte) -> value.ToString "x2")
        |> String.concat ""

    let private currentHead (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT COALESCE(MAX(seq), 0) FROM semantic_events;"
        command.ExecuteScalar() |> Convert.ToInt64

    let private requireStateHead (expected: int64) (state: State) =
        if sequenceValue state.head <> expected then
            failwithf "state head %d does not match semantic sequence %d" (sequenceValue state.head) expected

    let private currentState (connection: SqliteConnection) (transaction: SqliteTransaction) (head: int64) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT watermark, state_json FROM snapshots WHERE id=1;"
        use reader = command.ExecuteReader()

        if reader.Read() then
            let watermark = reader.GetInt64 0
            let state = Json.deserialize<State> (reader.GetString 1)

            if watermark <> head || sequenceValue state.head <> head then
                failwith "the authoritative snapshot does not match semantic history"

            state
        elif head = 0L then
            State.initial
        else
            failwith "semantic history has no authoritative snapshot"

    let private insertSemantic
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (timestamp: int64)
        (event: Event)
        (state: State)
        =
        let sequence = currentHead connection transaction + 1L
        let before = currentState connection transaction (sequence - 1L)

        let expected, _ = Decide.decide before event

        if expected = before then
            failwithf "semantic event at sequence %d is not admissible" sequence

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
            INSERT INTO snapshots(id, watermark, state_json) VALUES (1, @watermark, @state)
            ON CONFLICT(id) DO UPDATE SET watermark=excluded.watermark, state_json=excluded.state_json;
            """

        parameter command "@watermark" (sequenceValue watermark)
        parameter command "@state" (Json.serialize state)
        command.ExecuteNonQuery() |> ignore

    let readSnapshot (dir: string) : SemanticSnapshot option =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT watermark, state_json FROM snapshots WHERE id=1;"
        use reader = command.ExecuteReader()

        if reader.Read() then
            let watermark = SemanticSeq(reader.GetInt64 0)
            let state = Json.deserialize<State> (reader.GetString 1)
            requireStateHead (sequenceValue watermark) state

            Some { watermark = watermark; state = state }
        else
            None

    let readSemanticAfter (dir: string) (watermark: SemanticSeq) : SemanticRecord list =
        use connection = openConnection dir

        let (SemanticSeq requested) = watermark

        if requested < 0L then
            invalidArg "watermark" "a semantic watermark cannot be negative"

        use validate = connection.CreateCommand()
        validate.CommandText <- "SELECT COUNT(*), COALESCE(MIN(seq), 0), COALESCE(MAX(seq), 0) FROM semantic_events;"

        use summary = validate.ExecuteReader()
        summary.Read() |> ignore
        let count = summary.GetInt64 0
        let minimum = summary.GetInt64 1
        let maximum = summary.GetInt64 2
        summary.Close()

        if (count > 0L && (minimum <> 1L || maximum <> count)) || requested > maximum then
            failwith "semantic history is not a gapless sequence from genesis"

        use command = connection.CreateCommand()
        command.CommandText <- "SELECT seq, ts, event_json FROM semantic_events WHERE seq > @watermark ORDER BY seq;"
        parameter command "@watermark" (sequenceValue watermark)
        use reader = command.ExecuteReader()
        let records = ResizeArray<SemanticRecord>()

        while reader.Read() do
            records.Add
                { sequence = SemanticSeq(reader.GetInt64 0)
                  timestamp = reader.GetInt64 1
                  event = Json.deserialize<Event> (reader.GetString 2) }

        List.ofSeq records

    let writeRecoverySnapshot (dir: string) (watermark: SemanticSeq) (state: State) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        writeSnapshot connection transaction watermark state
        transaction.Commit()

    let private inputIdentityAndDigest (input: AuthenticatedInput) =
        let (InputId inputId) = input.inputId
        let (Principal principal) = input.principal
        let payloadDigest = digest (Json.serialize input)
        inputId, principal, payloadDigest

    let private requireInputAdmissionAvailable (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT EXISTS (SELECT 1 FROM model_attempts WHERE status='Open');"

        if Convert.ToInt64(command.ExecuteScalar()) <> 0L then
            failwith "semantic input admission is owned by an open model attempt"

    let checkInput (dir: string) (input: AuthenticatedInput) : ExistingInput option =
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
        (input: AuthenticatedInput)
        (admittedContent: ContentPart list)
        (state: State)
        : InputCommit =
        let inputId, principal, payloadDigest = inputIdentityAndDigest input
        let admittedEvent = Input(input.principal, admittedContent)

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
            existing.CommandText <- "SELECT 1 FROM effect_attempts WHERE call_id=@call_id;"
            parameter existing "@call_id" (callIdText callId)

            if not (isNull (existing.ExecuteScalar())) then
                failwith "a tool outcome with an effect attempt must use the effect completion transaction"

            let sequence = insertSemantic connection transaction timestamp event state
            writeSnapshot connection transaction sequence state
            transaction.Commit()
            sequence
        | _ -> invalidArg "event" "only a tool outcome can commit through the no-effect path"

    let private insertRevision (table: string) (revision: string) (payload: string) (dir: string) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use read = connection.CreateCommand()
        read.Transaction <- transaction

        read.CommandText <-
            sprintf
                "SELECT %s FROM %s WHERE revision=@revision;"
                (if table = "authority_revisions" then
                     "payload_json"
                 else
                     "catalog_json")
                table

        parameter read "@revision" revision
        let existing = read.ExecuteScalar()

        if isNull existing then
            use insert = connection.CreateCommand()
            insert.Transaction <- transaction

            let column =
                if table = "authority_revisions" then
                    "payload_json"
                else
                    "catalog_json"

            insert.CommandText <- sprintf "INSERT INTO %s(revision, %s) VALUES (@revision, @payload);" table column
            parameter insert "@revision" revision
            parameter insert "@payload" payload
            insert.ExecuteNonQuery() |> ignore
        elif unbox<string> existing <> payload then
            failwithf "revision %s was reused with conflicting content" revision

        transaction.Commit()

    let registerAuthority (dir: string) (revision: AuthorityRevision) (payload: string) =
        insertRevision "authority_revisions" (authorityRevisionValue revision) payload dir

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

    let createGenesis (dir: string) (genesis: GenesisRecord) (state: State) =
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
            writeSnapshot connection transaction (SemanticSeq 0L) state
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

    let private modelStatus (status: ModelAttemptStatus) =
        match status with
        | ModelOpen -> "Open"
        | ModelAccepted -> "Accepted"
        | ModelFailed -> "Failed"
        | ModelInterrupted -> "Interrupted"

    let private parseModelAttempt storedStatus storedReplySequence json =
        let attempt = Json.deserialize<ModelAttempt> json

        if modelStatus attempt.status <> storedStatus then
            failwithf "model attempt %s status column contradicts its record" attempt.id

        if attempt.replySeq <> storedReplySequence then
            failwithf "model attempt %s reply lineage column contradicts its record" attempt.id

        attempt

    let openModelAttempt (dir: string) (attempt: ModelAttempt) =
        if attempt.status <> ModelOpen then
            invalidArg "attempt" "a new model attempt must be Open"

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        let head = currentHead connection transaction
        let state = currentState connection transaction head

        if not (Decide.due state) then
            failwith "a model attempt can open only when the semantic state is due"

        if attempt.basedOn <> SemanticSeq head then
            failwith "model attempt does not match the current semantic head"

        use openCount = connection.CreateCommand()
        openCount.Transaction <- transaction
        openCount.CommandText <- "SELECT COUNT(*) FROM model_attempts WHERE status='Open';"

        if Convert.ToInt64(openCount.ExecuteScalar()) <> 0L then
            failwith "the current semantic step already has an open model attempt"

        requireRevision connection transaction "authority_revisions" (authorityRevisionValue attempt.authorityRevision)

        requireRevision
            connection
            transaction
            "authority_revisions"
            (authorityRevisionValue attempt.toolAuthorityRevision)

        requireRevision connection transaction "catalog_revisions" (catalogRevisionValue attempt.catalogRevision)

        requireBindingSet
            connection
            transaction
            { catalogRevision = attempt.catalogRevision
              authorityRevision = attempt.toolAuthorityRevision
              bindingSetDigest = attempt.bindingSetDigest }

        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "INSERT INTO model_attempts(id, status, attempt_json) VALUES (@id, 'Open', @attempt);"
        parameter command "@id" attempt.id
        parameter command "@attempt" (Json.serialize attempt)
        command.ExecuteNonQuery() |> ignore
        transaction.Commit()

    let private readModelAttempt
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (id: string)
        : ModelAttempt option =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT status, reply_seq, attempt_json FROM model_attempts WHERE id=@id;"
        parameter command "@id" id
        use reader = command.ExecuteReader()

        if reader.Read() then
            let replySequence =
                if reader.IsDBNull 1 then
                    None
                else
                    Some(SemanticSeq(reader.GetInt64 1))

            Some(parseModelAttempt (reader.GetString 0) replySequence (reader.GetString 2))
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
            "SELECT status, reply_seq, attempt_json FROM model_attempts WHERE reply_seq=@reply_seq AND status='Accepted';"

        parameter command "@reply_seq" (sequenceValue replySequence)
        use reader = command.ExecuteReader()

        if reader.Read() then
            parseModelAttempt (reader.GetString 0) (Some(SemanticSeq(reader.GetInt64 1))) (reader.GetString 2)
        else
            failwithf "semantic reply %d has no accepted model attempt" (sequenceValue replySequence)

    let private updateModelAttempt
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: ModelAttempt)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "UPDATE model_attempts SET status=@status, reply_seq=@reply_seq, attempt_json=@attempt WHERE id=@id;"

        parameter command "@status" (modelStatus attempt.status)

        parameter
            command
            "@reply_seq"
            (attempt.replySeq
             |> Option.map (sequenceValue >> box)
             |> Option.defaultValue DBNull.Value)

        parameter command "@attempt" (Json.serialize attempt)
        parameter command "@id" attempt.id
        command.ExecuteNonQuery() |> ignore

    let failModelAttempt (dir: string) (id: string) (error: string) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()

        match readModelAttempt connection transaction id with
        | Some attempt when attempt.status = ModelOpen ->
            updateModelAttempt
                connection
                transaction
                { attempt with
                    status = ModelFailed
                    error = Some error }
        | Some _ -> failwithf "model attempt %s is not open" id
        | None -> failwithf "unknown model attempt %s" id

        transaction.Commit()

    let interruptOpenModelAttempts (dir: string) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT attempt_json FROM model_attempts WHERE status='Open';"
        use reader = command.ExecuteReader()
        let attempts = ResizeArray<ModelAttempt>()

        while reader.Read() do
            let attempt = Json.deserialize<ModelAttempt> (reader.GetString 0)

            if attempt.status <> ModelOpen then
                failwithf "model attempt %s status column contradicts its record" attempt.id

            attempts.Add attempt

        reader.Close()

        for attempt in attempts do
            updateModelAttempt
                connection
                transaction
                { attempt with
                    status = ModelInterrupted
                    error = Some "process interrupted" }

        transaction.Commit()
        attempts.Count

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
            | Some attempt when attempt.status = ModelOpen -> attempt
            | Some _ -> failwithf "model attempt %s is not open" attemptId
            | None -> failwithf "unknown model attempt %s" attemptId

        use catalogCommand = connection.CreateCommand()
        catalogCommand.Transaction <- transaction
        catalogCommand.CommandText <- "SELECT catalog_json FROM catalog_revisions WHERE revision=@revision;"
        parameter catalogCommand "@revision" (catalogRevisionValue attempt.catalogRevision)

        let catalog =
            match catalogCommand.ExecuteScalar() with
            | null -> failwith "the model attempt references an unknown catalog"
            | json -> Json.deserialize<ToolCatalogView> (unbox<string> json)

        let offeredContracts = catalog.tools |> List.map _.contract |> Set.ofList
        let head = SemanticSeq(currentHead connection transaction)

        if head <> attempt.basedOn then
            failwith "model reply attempt head is no longer current"

        let replySequence = SemanticSeq(sequenceValue head + 1L)

        ReplyPart.calls replySequence parts
        |> List.iter (fun (_, contract, _) ->
            if not (Set.contains contract offeredContracts) then
                failwith "reply called a contract absent from its recorded catalog")

        let sequence = insertSemantic connection transaction timestamp event state

        updateModelAttempt
            connection
            transaction
            { attempt with
                status = ModelAccepted
                replySeq = Some sequence }

        match artifact with
        | Some value ->
            let record: StoredProviderArtifact =
                { artifactDigest = Digest(digest value)
                  artifact = value }

            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- "INSERT INTO provider_artifacts(reply_seq, artifact_json) VALUES (@seq, @artifact);"
            parameter command "@seq" (sequenceValue sequence)
            parameter command "@artifact" (Json.serialize record)
            command.ExecuteNonQuery() |> ignore
        | None -> ()

        let text =
            parts
            |> List.choose (function
                | ReplyPart.Content value -> Some(ContentPart.render value)
                | _ -> None)
            |> String.concat ""

        if text <> "" then
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- "INSERT INTO deliveries(seq, text, status) VALUES (@seq, @text, 'Pending');"
            parameter command "@seq" (sequenceValue sequence)
            parameter command "@text" text
            command.ExecuteNonQuery() |> ignore

        writeSnapshot connection transaction sequence state
        transaction.Commit()
        sequence

    let readModelAttempts (dir: string) : ModelAttempt list =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT status, reply_seq, attempt_json FROM model_attempts ORDER BY rowid;"
        use reader = command.ExecuteReader()
        let attempts = ResizeArray<ModelAttempt>()

        while reader.Read() do
            let replySequence =
                if reader.IsDBNull 1 then
                    None
                else
                    Some(SemanticSeq(reader.GetInt64 1))

            attempts.Add(parseModelAttempt (reader.GetString 0) replySequence (reader.GetString 2))

        List.ofSeq attempts

    let private effectStatus (attempt: EffectAttempt) =
        match attempt.outcome, attempt.quiescence with
        | None, MayStillRun -> "Open"
        | Some _, MayStillRun -> "Barrier"
        | Some _, ProvenStopped -> "Closed"
        | None, ProvenStopped -> invalidArg "attempt" "an effect cannot close without a semantic outcome"

    let private parseEffectAttempt storedStatus outcomeEventJson json =
        let persisted = Json.deserialize<EffectAttempt> json

        if persisted.outcome.IsSome then
            failwithf "effect attempt %s duplicates its semantic outcome" (callIdText persisted.callId)

        let outcome =
            outcomeEventJson
            |> Option.map (fun eventJson ->
                match Json.deserialize<Event> eventJson with
                | ToolResolved(callId, outcome) when callId = persisted.callId -> outcome
                | _ -> failwithf "effect attempt %s has invalid semantic outcome lineage" (callIdText persisted.callId))

        let attempt = { persisted with outcome = outcome }

        if effectStatus attempt <> storedStatus then
            failwithf "effect attempt %s status column contradicts its record" (callIdText attempt.callId)

        attempt

    let tryReadEffectAttempt (dir: string) (callId: ToolCallId) : EffectAttempt option =
        use connection = openConnection dir
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT e.status, e.attempt_json, s.event_json FROM effect_attempts e LEFT JOIN semantic_events s ON s.seq=e.outcome_seq WHERE e.call_id=@call_id;"

        parameter command "@call_id" (callIdText callId)
        use reader = command.ExecuteReader()

        if reader.Read() then
            let outcomeEvent = if reader.IsDBNull 2 then None else Some(reader.GetString 2)
            Some(parseEffectAttempt (reader.GetString 0) outcomeEvent (reader.GetString 1))
        else
            None

    let private requireEffectLineage
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: EffectAttempt)
        =
        let head = currentHead connection transaction
        let state = currentState connection transaction head

        match state.phase with
        | ToolsDue(pending, _) when
            pending.id = attempt.callId
            && pending.contract = attempt.contract
            && pending.args = attempt.args
            ->
            ()
        | _ -> failwith "effect attempt does not match the authoritative pending call"

        let (ToolCallId(SemanticSeq replySequence, _)) = attempt.callId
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

                if accepted.catalogRevision <> attempt.catalogRevision then
                    failwith "effect attempt catalog does not match its semantic reply"

                if accepted.toolAuthorityRevision <> attempt.authorityRevision then
                    failwith "effect attempt authority does not match its accepted model attempt"

                if accepted.bindingSetDigest <> attempt.bindingSetDigest then
                    failwith "effect attempt binding set does not match its accepted model attempt"

                let exactCall =
                    ReplyPart.calls (SemanticSeq replySequence) parts
                    |> List.exists (fun (id, contract, args) ->
                        id = attempt.callId && contract = attempt.contract && args = attempt.args)

                if not exactCall then
                    failwith "effect attempt does not match a call in its semantic reply"
            | _ -> failwith "effect attempt call id does not identify a semantic reply"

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
                |> List.exists (fun (id, _, _) -> id = callId)
                ->
                let attempt =
                    readAcceptedModelAttemptForReply connection transaction (SemanticSeq replySequence)

                { catalogRevision = attempt.catalogRevision
                  authorityRevision = attempt.toolAuthorityRevision
                  bindingSetDigest = attempt.bindingSetDigest }
            | _ -> failwith "tool call does not belong to its semantic reply"

    let openEffectAttempt (dir: string) (attempt: EffectAttempt) : EffectAttemptOpenResult =
        if attempt.outcome.IsSome || attempt.quiescence <> MayStillRun then
            invalidArg "attempt" "a new effect attempt must have no outcome and no proof of quiescence"

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        requireEffectLineage connection transaction attempt
        use read = connection.CreateCommand()
        read.Transaction <- transaction

        read.CommandText <-
            "SELECT e.status, e.attempt_json, s.event_json FROM effect_attempts e LEFT JOIN semantic_events s ON s.seq=e.outcome_seq WHERE e.call_id=@call_id;"

        parameter read "@call_id" (callIdText attempt.callId)
        use reader = read.ExecuteReader()

        if not (reader.Read()) then
            reader.Close()

            requireRevision
                connection
                transaction
                "authority_revisions"
                (authorityRevisionValue attempt.authorityRevision)

            requireRevision connection transaction "catalog_revisions" (catalogRevisionValue attempt.catalogRevision)

            requireBindingSet
                connection
                transaction
                { catalogRevision = attempt.catalogRevision
                  authorityRevision = attempt.authorityRevision
                  bindingSetDigest = attempt.bindingSetDigest }

            let (Digest contractDigest) = attempt.contract.contractDigest
            use binding = connection.CreateCommand()
            binding.Transaction <- transaction

            binding.CommandText <-
                "SELECT implementation_digest FROM catalog_bindings WHERE binding_revision=@revision AND contract_digest=@contract;"

            parameter binding "@revision" (digestValue attempt.bindingSetDigest)
            parameter binding "@contract" contractDigest
            let (Digest actualDigest) = attempt.implementationDigest

            match binding.ExecuteScalar() with
            | null -> failwith "catalog revision has no implementation binding for an accepted tool contract"
            | expected when unbox<string> expected <> actualDigest ->
                transaction.Commit()
                EffectBindingChanged(Digest(unbox<string> expected), attempt.implementationDigest)
            | _ ->
                use insert = connection.CreateCommand()
                insert.Transaction <- transaction

                insert.CommandText <-
                    "INSERT INTO effect_attempts(call_id, status, attempt_json) VALUES (@call_id, 'Open', @attempt);"

                parameter insert "@call_id" (callIdText attempt.callId)
                parameter insert "@attempt" (Json.serialize attempt)
                insert.ExecuteNonQuery() |> ignore
                transaction.Commit()
                EffectAttemptOpened
        else
            let outcomeEvent = if reader.IsDBNull 2 then None else Some(reader.GetString 2)

            let existing =
                parseEffectAttempt (reader.GetString 0) outcomeEvent (reader.GetString 1)

            reader.Close()

            if existing <> attempt then
                failwith "effect call id was reused with a different attempt record"

            transaction.Commit()
            EffectAttemptExists existing

    let readBlockingEffectAttempts (dir: string) : EffectAttempt list =
        use connection = openConnection dir
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT e.status, e.attempt_json, s.event_json FROM effect_attempts e LEFT JOIN semantic_events s ON s.seq=e.outcome_seq WHERE e.status IN ('Open','Barrier') ORDER BY e.rowid;"

        use reader = command.ExecuteReader()
        let attempts = ResizeArray<EffectAttempt>()

        while reader.Read() do
            let outcomeEvent = if reader.IsDBNull 2 then None else Some(reader.GetString 2)
            attempts.Add(parseEffectAttempt (reader.GetString 0) outcomeEvent (reader.GetString 1))

        List.ofSeq attempts

    let completeEffect
        (dir: string)
        (timestamp: int64)
        (callId: ToolCallId)
        (outcome: ToolOutcome)
        (quiescence: Quiescence)
        (state: State)
        : SemanticSeq =
        match outcome, quiescence with
        | Refused _, MayStillRun -> invalidArg "quiescence" "a refused effect must prove that its invocation stopped"
        | _ -> ()

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use read = connection.CreateCommand()
        read.Transaction <- transaction

        read.CommandText <-
            "SELECT e.status, e.attempt_json, s.event_json FROM effect_attempts e LEFT JOIN semantic_events s ON s.seq=e.outcome_seq WHERE e.call_id=@call_id;"

        parameter read "@call_id" (callIdText callId)
        use reader = read.ExecuteReader()

        let attempt =
            if reader.Read() then
                let outcomeEvent = if reader.IsDBNull 2 then None else Some(reader.GetString 2)
                parseEffectAttempt (reader.GetString 0) outcomeEvent (reader.GetString 1)
            else
                failwithf "unknown effect attempt %s" (callIdText callId)

        reader.Close()

        if attempt.outcome.IsSome then
            failwithf "effect attempt %s already has a semantic outcome" (callIdText callId)

        let sequence =
            insertSemantic connection transaction timestamp (ToolResolved(callId, outcome)) state

        let observed =
            { attempt with
                outcome = Some outcome
                quiescence = quiescence }

        let persisted = { observed with outcome = None }

        use update = connection.CreateCommand()
        update.Transaction <- transaction

        update.CommandText <-
            "UPDATE effect_attempts SET status=@status, outcome_seq=@outcome_seq, attempt_json=@attempt WHERE call_id=@call_id;"

        parameter update "@status" (effectStatus observed)
        parameter update "@outcome_seq" (sequenceValue sequence)
        parameter update "@attempt" (Json.serialize persisted)
        parameter update "@call_id" (callIdText callId)
        update.ExecuteNonQuery() |> ignore
        writeSnapshot connection transaction sequence state
        transaction.Commit()
        sequence

    let clearEffectBarrier (dir: string) (callId: ToolCallId) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use read = connection.CreateCommand()
        read.Transaction <- transaction

        read.CommandText <-
            "SELECT e.status, e.attempt_json, s.event_json FROM effect_attempts e LEFT JOIN semantic_events s ON s.seq=e.outcome_seq WHERE e.call_id=@call_id;"

        parameter read "@call_id" (callIdText callId)
        use reader = read.ExecuteReader()

        let attempt =
            if reader.Read() then
                let outcomeEvent = if reader.IsDBNull 2 then None else Some(reader.GetString 2)
                parseEffectAttempt (reader.GetString 0) outcomeEvent (reader.GetString 1)
            else
                failwithf "unknown effect attempt %s" (callIdText callId)

        reader.Close()

        match attempt.outcome, attempt.quiescence with
        | Some _, MayStillRun ->
            let closed =
                { attempt with
                    quiescence = ProvenStopped }

            let persisted = { closed with outcome = None }

            use update = connection.CreateCommand()
            update.Transaction <- transaction

            update.CommandText <-
                "UPDATE effect_attempts SET status='Closed', attempt_json=@attempt WHERE call_id=@call_id;"

            parameter update "@attempt" (Json.serialize persisted)
            parameter update "@call_id" (callIdText callId)
            update.ExecuteNonQuery() |> ignore
            transaction.Commit()
        | Some _, ProvenStopped -> transaction.Commit()
        | None, _ -> failwithf "effect attempt %s has no semantic outcome to close" (callIdText callId)

    let private parseProviderArtifact storedStatus storedReplySequence attemptJson artifactJson =
        let attempt = parseModelAttempt storedStatus (Some storedReplySequence) attemptJson

        if attempt.status <> ModelAccepted || attempt.replySeq <> Some storedReplySequence then
            failwithf "provider artifact at reply %d has no accepted model lineage" (sequenceValue storedReplySequence)

        let stored = Json.deserialize<StoredProviderArtifact> artifactJson

        if stored.artifactDigest <> Digest(digest stored.artifact) then
            failwith "provider artifact digest mismatch"

        { replySeq = storedReplySequence
          basedOn = attempt.basedOn
          frameDigest = attempt.frameDigest
          model = attempt.model
          provider = attempt.provider
          endpoint = attempt.endpoint
          credentialPrincipal = attempt.credentialPrincipal
          authorityRevision = attempt.authorityRevision
          catalogRevision = attempt.catalogRevision
          artifactDigest = stored.artifactDigest
          artifact = stored.artifact }

    let tryReadProviderArtifact (dir: string) (replySeq: SemanticSeq) : ProviderArtifact option =
        use connection = openConnection dir
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT p.artifact_json, m.status, m.reply_seq, m.attempt_json FROM provider_artifacts p LEFT JOIN model_attempts m ON m.reply_seq=p.reply_seq WHERE p.reply_seq=@seq;"

        parameter command "@seq" (sequenceValue replySeq)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        elif reader.IsDBNull 1 || reader.IsDBNull 2 || reader.IsDBNull 3 then
            failwithf "provider artifact at reply %d has no model attempt" (sequenceValue replySeq)
        else
            Some(
                parseProviderArtifact
                    (reader.GetString 1)
                    (SemanticSeq(reader.GetInt64 2))
                    (reader.GetString 3)
                    (reader.GetString 0)
            )

    let private readProviderArtifactsFromOption (dir: string) (first: SemanticSeq option) : ProviderArtifact list =
        use connection = openConnection dir
        use command = connection.CreateCommand()

        command.CommandText <-
            match first with
            | Some sequence ->
                parameter command "@first" (sequenceValue sequence)
                "SELECT p.artifact_json, m.status, m.reply_seq, m.attempt_json FROM provider_artifacts p LEFT JOIN model_attempts m ON m.reply_seq=p.reply_seq WHERE p.reply_seq >= @first ORDER BY p.reply_seq;"
            | None ->
                "SELECT p.artifact_json, m.status, m.reply_seq, m.attempt_json FROM provider_artifacts p LEFT JOIN model_attempts m ON m.reply_seq=p.reply_seq ORDER BY p.reply_seq;"

        use reader = command.ExecuteReader()
        let artifacts = ResizeArray<ProviderArtifact>()

        while reader.Read() do
            if reader.IsDBNull 1 || reader.IsDBNull 2 || reader.IsDBNull 3 then
                failwith "provider artifact has no model attempt"

            artifacts.Add(
                parseProviderArtifact
                    (reader.GetString 1)
                    (SemanticSeq(reader.GetInt64 2))
                    (reader.GetString 3)
                    (reader.GetString 0)
            )

        List.ofSeq artifacts

    let readProviderArtifacts (dir: string) : ProviderArtifact list =
        readProviderArtifactsFromOption dir None

    let readProviderArtifactsFrom (dir: string) (first: SemanticSeq) : ProviderArtifact list =
        readProviderArtifactsFromOption dir (Some first)

    let pendingDeliveries (dir: string) : PendingDelivery list =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT seq, text FROM deliveries WHERE status='Pending' ORDER BY seq;"
        use reader = command.ExecuteReader()
        let deliveries = ResizeArray<PendingDelivery>()

        while reader.Read() do
            deliveries.Add
                { sequence = SemanticSeq(reader.GetInt64 0)
                  text = reader.GetString 1 }

        List.ofSeq deliveries

    let markDelivered (dir: string) (sequence: SemanticSeq) =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "UPDATE deliveries SET status='Delivered' WHERE seq=@seq;"
        parameter command "@seq" (sequenceValue sequence)
        command.ExecuteNonQuery() |> ignore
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
