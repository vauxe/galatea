namespace Galatea.Runtime

open System
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Core
open Microsoft.Data.Sqlite

module Store =

    let statePath (dir: string) = Path.Combine(dir, "state.sqlite")

    let private sequenceValue (SemanticSeq sequence) = sequence
    let private authorityRevisionValue (AuthorityRevision revision) = revision
    let private catalogRevisionValue (CatalogRevision revision) = revision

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
            CREATE TABLE catalog_bindings (
                revision TEXT NOT NULL,
                contract_digest TEXT NOT NULL,
                implementation_digest TEXT NOT NULL,
                PRIMARY KEY (revision, contract_digest),
                FOREIGN KEY (revision) REFERENCES catalog_revisions(revision)
            );
            CREATE TABLE model_attempts (
                id TEXT NOT NULL PRIMARY KEY,
                status TEXT NOT NULL CHECK (status IN ('Open','Accepted','Failed','Interrupted')),
                attempt_json TEXT NOT NULL
            );
            CREATE TABLE effect_attempts (
                call_id TEXT NOT NULL PRIMARY KEY,
                status TEXT NOT NULL CHECK (status IN ('Open','Terminal')),
                attempt_json TEXT NOT NULL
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

        if Decide.absorbs before event then
            failwithf "semantic event at sequence %d is not admissible" sequence

        let expected, _ = Decide.decide before event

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

    let private inputIdentityAndDigest event =
        let inputId, principal =
            match event with
            | Input(InputId inputId, Principal principal, _) -> inputId, principal
            | _ -> invalidArg "event" "input persistence accepts Input only"

        let payloadDigest = digest (Json.serialize event)
        inputId, principal, payloadDigest

    let checkInput (dir: string) (rawEvent: Event) : ExistingInput option =
        let inputId, principal, payloadDigest = inputIdentityAndDigest rawEvent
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
        (rawEvent: Event)
        (admittedEvent: Event)
        (state: State)
        : InputCommit =
        let inputId, principal, payloadDigest = inputIdentityAndDigest rawEvent
        let admittedInputId, admittedPrincipal, _ = inputIdentityAndDigest admittedEvent

        if admittedInputId <> inputId || admittedPrincipal <> principal then
            invalidArg "admittedEvent" "input admission cannot change principal or input id"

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

    let commitPreOpenRefusal (dir: string) (timestamp: int64) (event: Event) (state: State) : SemanticSeq =
        match event with
        | ToolResolved(_, Refused _) ->
            use connection = openConnection dir
            use transaction = connection.BeginTransaction()
            let sequence = insertSemantic connection transaction timestamp event state
            writeSnapshot connection transaction sequence state
            transaction.Commit()
            sequence
        | _ -> invalidArg "event" "only a pre-open Refused tool outcome can commit without an attempt"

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

    let registerCatalogBindings (dir: string) (catalog: ToolCatalogView) (bindings: (ToolContractRef * Digest) list) =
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

        for contract, implementation in bindings do
            let (Digest contractDigest) = contract.contractDigest
            let (Digest implementationDigest) = implementation
            use read = connection.CreateCommand()
            read.Transaction <- transaction

            read.CommandText <-
                "SELECT implementation_digest FROM catalog_bindings WHERE revision=@revision AND contract_digest=@contract;"

            parameter read "@revision" (catalogRevisionValue catalog.revision)
            parameter read "@contract" contractDigest

            match read.ExecuteScalar() with
            | null ->
                use insert = connection.CreateCommand()
                insert.Transaction <- transaction

                insert.CommandText <-
                    "INSERT INTO catalog_bindings(revision, contract_digest, implementation_digest) VALUES (@revision, @contract, @implementation);"

                parameter insert "@revision" (catalogRevisionValue catalog.revision)
                parameter insert "@contract" contractDigest
                parameter insert "@implementation" implementationDigest
                insert.ExecuteNonQuery() |> ignore
            | existing when unbox<string> existing = implementationDigest -> ()
            | _ -> failwith "catalog binding revision was reused with a different implementation"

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

    let private parseModelAttempt storedStatus json =
        let attempt = Json.deserialize<ModelAttempt> json

        if modelStatus attempt.status <> storedStatus then
            failwithf "model attempt %s status column contradicts its record" attempt.id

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
            failwith "model attempt frontier does not match the current semantic head"

        use openCount = connection.CreateCommand()
        openCount.Transaction <- transaction
        openCount.CommandText <- "SELECT COUNT(*) FROM model_attempts WHERE status='Open';"

        if Convert.ToInt64(openCount.ExecuteScalar()) <> 0L then
            failwith "the current semantic step already has an open model attempt"

        requireRevision connection transaction "authority_revisions" (authorityRevisionValue attempt.authorityRevision)

        requireRevision connection transaction "catalog_revisions" (catalogRevisionValue attempt.catalogRevision)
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
        command.CommandText <- "SELECT status, attempt_json FROM model_attempts WHERE id=@id;"
        parameter command "@id" id
        use reader = command.ExecuteReader()

        if reader.Read() then
            Some(parseModelAttempt (reader.GetString 0) (reader.GetString 1))
        else
            None

    let private updateModelAttempt
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: ModelAttempt)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "UPDATE model_attempts SET status=@status, attempt_json=@attempt WHERE id=@id;"
        parameter command "@status" (modelStatus attempt.status)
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
        (event: Event)
        (state: State)
        (artifact: string option)
        : SemanticSeq =
        let turn =
            match event with
            | Reply(turn, _) -> turn
            | _ -> invalidArg "event" "acceptModelReply accepts Reply only"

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
        let replySequence = SemanticSeq(currentHead connection transaction + 1L)

        let calls =
            match event with
            | Reply(_, parts) ->
                parts
                |> List.choose (function
                    | ReplyPart.ToolCall(id, contract, _) -> Some(id, contract)
                    | ReplyPart.Content _ -> None)
            | _ -> []

        calls
        |> List.iteri (fun index (id, contract) ->
            if id <> ToolCallId(replySequence, index) then
                failwith "tool call ids must be ordered children of their reply sequence"

            if not (Set.contains contract offeredContracts) then
                failwith "reply called a contract absent from its recorded catalog")

        if
            turn.basedOn <> attempt.basedOn
            || turn.frameDigest <> attempt.frameDigest
            || turn.model <> attempt.model
            || turn.catalogRevision <> attempt.catalogRevision
        then
            failwith "reply lineage does not match its model attempt"

        let sequence = insertSemantic connection transaction timestamp event state

        updateModelAttempt
            connection
            transaction
            { attempt with
                status = ModelAccepted
                replySeq = Some sequence }

        match artifact with
        | Some value ->
            let record =
                { replySeq = sequence
                  basedOn = attempt.basedOn
                  frameDigest = attempt.frameDigest
                  model = attempt.model
                  provider = attempt.provider
                  endpoint = attempt.endpoint
                  credentialPrincipal = attempt.credentialPrincipal
                  authorityRevision = attempt.authorityRevision
                  catalogRevision = attempt.catalogRevision
                  artifactDigest = Digest(digest value)
                  artifact = value }

            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- "INSERT INTO provider_artifacts(reply_seq, artifact_json) VALUES (@seq, @artifact);"
            parameter command "@seq" (sequenceValue sequence)
            parameter command "@artifact" (Json.serialize record)
            command.ExecuteNonQuery() |> ignore
        | None -> ()

        let text =
            match event with
            | Reply(_, parts) ->
                parts
                |> List.choose (function
                    | ReplyPart.Content(Text value) -> Some value
                    | _ -> None)
                |> String.concat ""
            | _ -> ""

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
        command.CommandText <- "SELECT status, attempt_json FROM model_attempts ORDER BY rowid;"
        use reader = command.ExecuteReader()
        let attempts = ResizeArray<ModelAttempt>()

        while reader.Read() do
            attempts.Add(parseModelAttempt (reader.GetString 0) (reader.GetString 1))

        List.ofSeq attempts

    let private effectStatus (status: EffectAttemptStatus) =
        match status with
        | EffectOpen -> "Open"
        | EffectTerminal -> "Terminal"

    let private parseEffectAttempt storedStatus json =
        let attempt = Json.deserialize<EffectAttempt> json

        if effectStatus attempt.status <> storedStatus then
            failwithf "effect attempt %s status column contradicts its record" (callIdText attempt.callId)

        attempt

    let tryReadEffectAttempt (dir: string) (callId: ToolCallId) : EffectAttempt option =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT status, attempt_json FROM effect_attempts WHERE call_id=@call_id;"
        parameter command "@call_id" (callIdText callId)
        use reader = command.ExecuteReader()

        if reader.Read() then
            Some(parseEffectAttempt (reader.GetString 0) (reader.GetString 1))
        else
            None

    let private requireEffectLineage
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: EffectAttempt)
        =
        let head = currentHead connection transaction
        let state = currentState connection transaction head

        match state.pendingToolCalls with
        | pending :: _ when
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
            | Reply(turn, parts) ->
                if turn.catalogRevision <> attempt.catalogRevision then
                    failwith "effect attempt catalog does not match its semantic reply"

                let exactCall =
                    parts
                    |> List.exists (function
                        | ReplyPart.ToolCall(id, contract, args) ->
                            id = attempt.callId && contract = attempt.contract && args = attempt.args
                        | ReplyPart.Content _ -> false)

                if not exactCall then
                    failwith "effect attempt does not match a call in its semantic reply"
            | _ -> failwith "effect attempt call id does not identify a semantic reply"

    let readCallCatalogRevision (dir: string) (ToolCallId(SemanticSeq replySequence, _) as callId) =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT event_json FROM semantic_events WHERE seq=@seq;"
        parameter command "@seq" replySequence

        match command.ExecuteScalar() with
        | null -> failwith "tool call references a missing semantic reply"
        | json ->
            match Json.deserialize<Event> (unbox<string> json) with
            | Reply(turn, parts) when
                parts
                |> List.exists (function
                    | ReplyPart.ToolCall(id, _, _) -> id = callId
                    | ReplyPart.Content _ -> false)
                ->
                turn.catalogRevision
            | _ -> failwith "tool call does not belong to its semantic reply"

    let openEffectAttempt (dir: string) (attempt: EffectAttempt) : EffectAttemptOpenResult =
        if attempt.status <> EffectOpen || attempt.outcome.IsSome then
            invalidArg "attempt" "a new effect attempt must be open without an outcome"

        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        requireEffectLineage connection transaction attempt
        use read = connection.CreateCommand()
        read.Transaction <- transaction
        read.CommandText <- "SELECT status, attempt_json FROM effect_attempts WHERE call_id=@call_id;"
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
            let (Digest contractDigest) = attempt.contract.contractDigest
            use binding = connection.CreateCommand()
            binding.Transaction <- transaction

            binding.CommandText <-
                "SELECT implementation_digest FROM catalog_bindings WHERE revision=@revision AND contract_digest=@contract;"

            parameter binding "@revision" (catalogRevisionValue attempt.catalogRevision)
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
            let existing = parseEffectAttempt (reader.GetString 0) (reader.GetString 1)
            reader.Close()

            if existing <> attempt then
                failwith "effect call id was reused with a different attempt record"

            transaction.Commit()
            EffectAttemptExists existing

    let readOpenEffectAttempts (dir: string) : EffectAttempt list =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT status, attempt_json FROM effect_attempts WHERE status='Open' ORDER BY rowid;"
        use reader = command.ExecuteReader()
        let attempts = ResizeArray<EffectAttempt>()

        while reader.Read() do
            attempts.Add(parseEffectAttempt (reader.GetString 0) (reader.GetString 1))

        List.ofSeq attempts

    let completeEffect
        (dir: string)
        (timestamp: int64)
        (callId: ToolCallId)
        (outcome: ToolOutcome)
        (state: State)
        : SemanticSeq =
        use connection = openConnection dir
        use transaction = connection.BeginTransaction()
        use read = connection.CreateCommand()
        read.Transaction <- transaction
        read.CommandText <- "SELECT status, attempt_json FROM effect_attempts WHERE call_id=@call_id;"
        parameter read "@call_id" (callIdText callId)
        use reader = read.ExecuteReader()

        let attempt =
            if reader.Read() then
                parseEffectAttempt (reader.GetString 0) (reader.GetString 1)
            else
                failwithf "unknown effect attempt %s" (callIdText callId)

        reader.Close()

        if attempt.status <> EffectOpen then
            failwithf "effect attempt %s is terminal" (callIdText callId)

        let sequence =
            insertSemantic connection transaction timestamp (ToolResolved(callId, outcome)) state

        let terminal =
            { attempt with
                status = EffectTerminal
                outcome = Some outcome }

        use update = connection.CreateCommand()
        update.Transaction <- transaction

        update.CommandText <-
            "UPDATE effect_attempts SET status='Terminal', attempt_json=@attempt WHERE call_id=@call_id;"

        parameter update "@attempt" (Json.serialize terminal)
        parameter update "@call_id" (callIdText callId)
        update.ExecuteNonQuery() |> ignore
        writeSnapshot connection transaction sequence state
        transaction.Commit()
        sequence

    let tryReadProviderArtifact (dir: string) (replySeq: SemanticSeq) : ProviderArtifact option =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT artifact_json FROM provider_artifacts WHERE reply_seq=@seq;"
        parameter command "@seq" (sequenceValue replySeq)

        match command.ExecuteScalar() with
        | null -> None
        | json ->
            let artifact = Json.deserialize<ProviderArtifact> (unbox<string> json)

            if artifact.artifactDigest <> Digest(digest artifact.artifact) then
                failwith "provider artifact digest mismatch"

            Some artifact

    let readProviderArtifacts (dir: string) : ProviderArtifact list =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT artifact_json FROM provider_artifacts ORDER BY reply_seq;"
        use reader = command.ExecuteReader()
        let artifacts = ResizeArray<ProviderArtifact>()

        while reader.Read() do
            let artifact = Json.deserialize<ProviderArtifact> (reader.GetString 0)

            if artifact.artifactDigest <> Digest(digest artifact.artifact) then
                failwith "provider artifact digest mismatch"

            artifacts.Add artifact

        List.ofSeq artifacts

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

    let disarmWake (dir: string) (Instant milliseconds) =
        use connection = openConnection dir
        use command = connection.CreateCommand()
        command.CommandText <- "DELETE FROM wakes WHERE ms=@ms;"
        parameter command "@ms" milliseconds
        command.ExecuteNonQuery() |> ignore
