namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

// An in-flight tool command awaiting dispatch. `Queued` never ran; `Started` began executing (crash-suspect on
// redrive); `Done` is settled. A command's outcome is journaled as its `ToolResolved` event, not here. The model
// step is never an outbox entry — `Decide.due` re-derives it from the folded state.
type OutboxStatus =
    | Queued
    | Started
    | Done

type OutboxEntry =
    { id: string // "seq:index" — emission order, and a stable idempotency key passed to a re-driven sink
      command: Command
      status: OutboxStatus }

type LedgerRecord = { seq: int; ts: int64; event: Event } // ts = epoch-ms the event was committed
type Snapshot = { watermark: int; state: State }

// The instance store. `state.sqlite` is the authoritative structured store for events, the current snapshot,
// the command outbox, and armed wakes. Human-readable memory projections and logs live beside it, not inside the
// model of the fold. Writes are idempotent so tail-replay re-applies a fold's outbox without disturbing commands that
// already progressed.
module Store =

    let statePath (dir: string) = Path.Combine(dir, "state.sqlite")

    let private orderOf (id: string) =
        match id.Split(':') with
        | [| s; i |] ->
            match Int32.TryParse s, Int32.TryParse i with
            | (true, seq), (true, idx) when seq >= 1 && idx >= 0 && id = sprintf "%d:%d" seq idx -> (seq, idx)
            | _ -> failwithf "malformed outbox id %s" id
        | _ -> failwithf "malformed outbox id %s" id

    let private statusText =
        function
        | Queued -> "Queued"
        | Started -> "Started"
        | Done -> "Done"

    let private parseStatus =
        function
        | "Queued" -> Queued
        | "Started" -> Started
        | "Done" -> Done
        | other -> failwithf "unreadable outbox status %s (corruption or unknown schema)" other

    let private sqliteConstraintCheck = 275

    let private connectionString dir =
        let b = SqliteConnectionStringBuilder()
        b.DataSource <- statePath dir
        b.ToString()

    let private openConnection dir =
        let conn = new SqliteConnection(connectionString dir)
        conn.Open()

        for pragma in
            [ "PRAGMA foreign_keys=ON;"
              "PRAGMA busy_timeout=5000;"
              "PRAGMA synchronous=FULL;" ] do
            use cmd = conn.CreateCommand()
            cmd.CommandText <- pragma
            cmd.ExecuteNonQuery() |> ignore

        conn

    let private exec (conn: SqliteConnection) (sql: string) =
        use cmd = conn.CreateCommand()
        cmd.CommandText <- sql
        cmd.ExecuteNonQuery() |> ignore

    let private execScalar (conn: SqliteConnection) (sql: string) =
        use cmd = conn.CreateCommand()
        cmd.CommandText <- sql
        cmd.ExecuteScalar() |> ignore

    let private parameter (cmd: SqliteCommand) name (value: obj) =
        cmd.Parameters.AddWithValue(name, value) |> ignore

    type private EventStats =
        { count: int64
          minSeq: int64
          maxSeq: int64 }

    let private eventStats (conn: SqliteConnection) (tx: SqliteTransaction option) =
        use cmd = conn.CreateCommand()

        match tx with
        | Some t -> cmd.Transaction <- t
        | None -> ()

        cmd.CommandText <- "SELECT COUNT(*), COALESCE(MIN(seq), 0), COALESCE(MAX(seq), 0) FROM events;"
        use reader = cmd.ExecuteReader()
        reader.Read() |> ignore

        { count = reader.GetInt64 0
          minSeq = reader.GetInt64 1
          maxSeq = reader.GetInt64 2 }

    let private validateEventSequenceTx (conn: SqliteConnection) (tx: SqliteTransaction option) =
        let s = eventStats conn tx

        if s.count = 0L then
            0L
        elif s.minSeq <> 1L || s.count <> s.maxSeq then
            failwithf
                "ledger events in %s are not contiguous (count %d, min seq %d, max seq %d) — refusing to skip a missing message"
                conn.DataSource
                s.count
                s.minSeq
                s.maxSeq
        else
            s.maxSeq

    let private validateEventSequence conn = validateEventSequenceTx conn None

    let private validateSnapshotWatermarkAgainst (source: string) (maxSeq: int64) watermark =
        if watermark < 0 then
            failwithf "snapshot watermark %d is invalid (corruption)" watermark

        if int64 watermark > maxSeq then
            failwithf "snapshot watermark %d exceeds max event seq %d in %s (corruption)" watermark maxSeq source

    let private validateSnapshotWatermark (conn: SqliteConnection) tx watermark =
        validateSnapshotWatermarkAgainst conn.DataSource (validateEventSequenceTx conn tx) watermark

    let private validateState source (state: State) =
        if (not state.callOwed) && not (Set.isEmpty state.pendingToolCalls) then
            failwithf "snapshot state in %s has pending tool calls but no owed model step (corruption)" source

    let private requireNextEventSeq conn tx seq =
        if seq < 1 then
            failwithf "event seq %d is invalid; ledger events start at 1" seq

        let s = eventStats conn (Some tx)
        let expected = s.maxSeq + 1L

        if int64 seq <> expected then
            failwithf "event seq %d is not the next append position %d (corruption or caller bug)" seq expected

    let private tableExists (conn: SqliteConnection) table =
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT 1 FROM sqlite_master WHERE type = 'table' AND lower(name) = lower(@name);"
        parameter cmd "@name" table
        not (isNull (cmd.ExecuteScalar()))

    type private ColumnInfo =
        { name: string
          notNull: bool
          primaryKeyOrdinal: int }

    let private tableInfo (conn: SqliteConnection) table =
        use cmd = conn.CreateCommand()
        cmd.CommandText <- sprintf "PRAGMA table_info(%s);" table
        use reader = cmd.ExecuteReader()
        let columns = ResizeArray<ColumnInfo>()

        while reader.Read() do
            columns.Add
                { name = reader.GetString(1).ToLowerInvariant()
                  notNull = reader.GetInt32(3) <> 0
                  primaryKeyOrdinal = reader.GetInt32(5) }

        List.ofSeq columns

    let private tableColumns conn table =
        tableInfo conn table |> List.map (fun c -> c.name) |> Set.ofList

    let private tablePrimaryKey conn table =
        tableInfo conn table
        |> List.choose (fun c ->
            if c.primaryKeyOrdinal > 0 then
                Some(c.primaryKeyOrdinal, c.name)
            else
                None)
        |> List.sortBy fst
        |> List.map snd

    let private tableNotNullColumns conn table =
        tableInfo conn table
        |> List.filter (fun c -> c.notNull)
        |> List.map (fun c -> c.name)
        |> Set.ofList

    let private tableSql (conn: SqliteConnection) table =
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT sql FROM sqlite_master WHERE type = 'table' AND lower(name) = lower(@name);"
        parameter cmd "@name" table

        match cmd.ExecuteScalar() with
        | :? string as sql -> sql
        | _ -> failwithf "state.sqlite table '%s' has no schema SQL (corruption or unsupported schema)" table

    let private normalizedTableSql conn table =
        tableSql conn table
        |> Seq.filter (fun c -> not (Char.IsWhiteSpace c))
        |> Seq.map Char.ToLowerInvariant
        |> Array.ofSeq
        |> String

    let private requireNormalizedSchema conn table (fragment: string) =
        if not ((normalizedTableSql conn table).Contains(fragment, StringComparison.Ordinal)) then
            failwithf
                "state.sqlite table '%s' is missing required schema fragment %s (unsupported schema)"
                table
                fragment

    let private expectSuccess (conn: SqliteConnection) description sql bind =
        use tx = conn.BeginTransaction()

        try
            use cmd = conn.CreateCommand()
            cmd.Transaction <- tx
            cmd.CommandText <- sql
            bind cmd
            cmd.ExecuteNonQuery() |> ignore
        with :? SqliteException as ex ->
            failwithf
                "state.sqlite %s probe failed unexpectedly with SQLite error %d/%d (unsupported schema): %s"
                description
                ex.SqliteErrorCode
                ex.SqliteExtendedErrorCode
                ex.Message

        tx.Rollback()

    let private expectCheckConstraint (conn: SqliteConnection) description sql bind =
        use tx = conn.BeginTransaction()

        let failedWithCheck =
            try
                use cmd = conn.CreateCommand()
                cmd.Transaction <- tx
                cmd.CommandText <- sql
                bind cmd
                cmd.ExecuteNonQuery() |> ignore
                false
            with
            | :? SqliteException as ex when ex.SqliteExtendedErrorCode = sqliteConstraintCheck -> true
            | :? SqliteException as ex ->
                failwithf
                    "state.sqlite %s probe failed with SQLite error %d/%d instead of CHECK constraint (unsupported schema or corrupt data): %s"
                    description
                    ex.SqliteErrorCode
                    ex.SqliteExtendedErrorCode
                    ex.Message

        tx.Rollback()

        if not failedWithCheck then
            failwithf "state.sqlite does not enforce %s (unsupported schema)" description

    let private validateConstraintBehavior (conn: SqliteConnection) =
        expectSuccess
            conn
            "snapshots.id = 1"
            "DELETE FROM snapshots; INSERT INTO snapshots(id, watermark, state_json) VALUES (1, 0, @state_json);"
            (fun cmd -> parameter cmd "@state_json" (Json.serialize State.initial))

        expectCheckConstraint
            conn
            "snapshots.id = 1"
            "DELETE FROM snapshots; INSERT INTO snapshots(id, watermark, state_json) VALUES (2, 0, @state_json);"
            (fun cmd -> parameter cmd "@state_json" (Json.serialize State.initial))

        for badId in [ -1; 0; 2 ] do
            expectCheckConstraint
                conn
                "snapshots.id = 1"
                "DELETE FROM snapshots; INSERT INTO snapshots(id, watermark, state_json) VALUES (@id, 0, @state_json);"
                (fun cmd ->
                    parameter cmd "@id" (int64 badId)
                    parameter cmd "@state_json" (Json.serialize State.initial))

        for idx, status in [ 0, "Queued"; 1, "Started"; 2, "Done" ] do
            expectSuccess
                conn
                "outbox.status allowed values"
                "DELETE FROM outbox WHERE id = @id; INSERT INTO outbox(id, seq, idx, command_json, status) VALUES (@id, 2147483647, @idx, @command_json, @status);"
                (fun cmd ->
                    parameter cmd "@id" (sprintf "2147483647:%d" idx)
                    parameter cmd "@idx" (int64 idx)

                    parameter
                        cmd
                        "@command_json"
                        (Json.serialize (CallTool(ToolCallId(0, 0), ToolName "probe", Args "")))

                    parameter cmd "@status" status)

        for idx, status in [ 10, ""; 11, "Bogus"; 12, "queued"; 13, "Done "; 14, "Held"; 15, "Paced" ] do
            expectCheckConstraint
                conn
                "outbox.status allowed values"
                "DELETE FROM outbox WHERE id = @id; INSERT INTO outbox(id, seq, idx, command_json, status) VALUES (@id, 2147483647, @idx, @command_json, @status);"
                (fun cmd ->
                    parameter cmd "@id" (sprintf "2147483647:%d" idx)
                    parameter cmd "@idx" (int64 idx)

                    parameter
                        cmd
                        "@command_json"
                        (Json.serialize (CallTool(ToolCallId(0, 0), ToolName "probe", Args "")))

                    parameter cmd "@status" status)

        expectCheckConstraint
            conn
            "outbox.status allowed values"
            "DELETE FROM outbox WHERE id = '2147483647:2147483647'; INSERT INTO outbox(id, seq, idx, command_json, status) VALUES ('2147483647:2147483647', 2147483647, 2147483647, @command_json, 'Bogus');"
            (fun cmd ->
                parameter cmd "@command_json" (Json.serialize (CallTool(ToolCallId(0, 0), ToolName "probe", Args ""))))

    let private validateSnapshotRows (conn: SqliteConnection) =
        let maxSeq = validateEventSequence conn
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT id, watermark, state_json FROM snapshots ORDER BY id;"
        use reader = cmd.ExecuteReader()

        while reader.Read() do
            let id = int (reader.GetInt64 0)

            if id <> 1 then
                failwithf "snapshot row id %d is invalid; only id = 1 is supported" id

            let watermark = int (reader.GetInt64 1)
            validateSnapshotWatermarkAgainst conn.DataSource maxSeq watermark
            let stateJson = reader.GetString 2

            try
                let state = Json.deserialize<State> stateJson
                validateState conn.DataSource state
            with ex ->
                failwithf
                    "unreadable snapshot payload at id=%d in %s (corruption or unknown schema): %s"
                    id
                    conn.DataSource
                    ex.Message

    let private validateOutboxRows (conn: SqliteConnection) =
        let maxSeq = validateEventSequence conn
        let seen = System.Collections.Generic.HashSet<int64 * int64>()
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT id, seq, idx, command_json, status FROM outbox ORDER BY seq, idx;"
        use reader = cmd.ExecuteReader()

        while reader.Read() do
            let id = reader.GetString 0
            let storedSeq = reader.GetInt64 1
            let storedIdx = reader.GetInt64 2
            let idSeq, idIdx = orderOf id

            if storedSeq < 1L || storedIdx < 0L then
                failwithf "outbox row %s stores invalid seq/index %d:%d (corruption)" id storedSeq storedIdx

            if storedSeq > maxSeq then
                failwithf
                    "outbox row %s references event seq %d beyond max event seq %d (corruption)"
                    id
                    storedSeq
                    maxSeq

            if (int64 idSeq, int64 idIdx) <> (storedSeq, storedIdx) then
                failwithf "outbox row %s stores seq/index %d:%d (corruption)" id storedSeq storedIdx

            if not (seen.Add(storedSeq, storedIdx)) then
                failwithf "duplicate outbox order %d:%d in %s (corruption)" storedSeq storedIdx conn.DataSource

            let commandJson = reader.GetString 3
            let status = reader.GetString 4
            parseStatus status |> ignore

            try
                Json.deserialize<Command> commandJson |> ignore
            with ex ->
                failwithf
                    "unreadable outbox payload at id=%s in %s (corruption or unknown schema): %s"
                    id
                    conn.DataSource
                    ex.Message

    let private validateOutboxTarget (conn: SqliteConnection) (tx: SqliteTransaction) id =
        let seq, idx = orderOf id
        let maxSeq = validateEventSequenceTx conn (Some tx)

        if int64 seq > maxSeq then
            failwithf
                "outbox id %s references event seq %d beyond max event seq %d (corruption or caller bug)"
                id
                seq
                maxSeq

        seq, idx

    let private validateSchema (conn: SqliteConnection) =
        let required =
            [ "events", [ "seq"; "ts"; "event_json" ]
              "snapshots", [ "id"; "watermark"; "state_json" ]
              "outbox", [ "id"; "seq"; "idx"; "command_json"; "status" ]
              "wakes", [ "ms" ]
              "metadata", [ "key"; "value" ] ]

        for table, columns in required do
            if not (tableExists conn table) then
                failwithf "state.sqlite is missing required table '%s' (corruption or unsupported store)" table

            let actual = tableColumns conn table

            for column in columns do
                if not (Set.contains column actual) then
                    failwithf
                        "state.sqlite table '%s' is missing required column '%s' (corruption or unsupported schema)"
                        table
                        column

        for table, pk in
            [ "events", [ "seq" ]
              "snapshots", [ "id" ]
              "outbox", [ "id" ]
              "wakes", [ "ms" ]
              "metadata", [ "key" ] ] do
            let actual = tablePrimaryKey conn table

            if actual <> pk then
                failwithf "state.sqlite table '%s' has primary key %A, expected %A (unsupported schema)" table actual pk

        for table, columns in
            [ "events", [ "ts"; "event_json" ]
              "snapshots", [ "watermark"; "state_json" ]
              "outbox", [ "id"; "seq"; "idx"; "command_json"; "status" ]
              "metadata", [ "key"; "value" ] ] do
            let actual = tableNotNullColumns conn table

            for column in columns do
                if not (Set.contains column actual) then
                    failwithf "state.sqlite table '%s' column '%s' must be NOT NULL (unsupported schema)" table column

        requireNormalizedSchema conn "snapshots" "check(id=1)"
        requireNormalizedSchema conn "outbox" "check(statusin('queued','started','done'))"
        validateConstraintBehavior conn

        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT value FROM metadata WHERE key = 'schema_version';"

        match cmd.ExecuteScalar() with
        | :? string as version when version = "1" -> ()
        | null -> failwith "state.sqlite has no schema_version metadata (corruption or unsupported schema)"
        | other -> failwithf "state.sqlite schema_version %O is unsupported" other

        validateEventSequence conn |> ignore

        do
            use eventCmd = conn.CreateCommand()
            eventCmd.CommandText <- "SELECT seq, event_json FROM events ORDER BY seq;"
            use events = eventCmd.ExecuteReader()

            while events.Read() do
                let seq = events.GetInt64 0

                try
                    Json.deserialize<Event> (events.GetString 1) |> ignore
                with ex ->
                    failwithf
                        "unreadable event payload at seq=%d in %s (corruption or unknown schema): %s"
                        seq
                        conn.DataSource
                        ex.Message

        validateSnapshotRows conn
        validateOutboxRows conn

    let private useRollbackJournal (conn: SqliteConnection) =
        execScalar conn "PRAGMA journal_mode=DELETE;"

    let private ensureSchema (conn: SqliteConnection) =
        exec
            conn
            """
            CREATE TABLE IF NOT EXISTS events (
                seq INTEGER PRIMARY KEY,
                ts INTEGER NOT NULL,
                event_json TEXT NOT NULL
            );
            """

        exec
            conn
            """
            CREATE TABLE IF NOT EXISTS snapshots (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                watermark INTEGER NOT NULL,
                state_json TEXT NOT NULL
            );
            """

        exec
            conn
            """
            CREATE TABLE IF NOT EXISTS outbox (
                id TEXT NOT NULL PRIMARY KEY,
                seq INTEGER NOT NULL,
                idx INTEGER NOT NULL,
                command_json TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('Queued', 'Started', 'Done'))
            );
            """

        exec conn "CREATE INDEX IF NOT EXISTS idx_outbox_order ON outbox(seq, idx);"

        exec
            conn
            """
            CREATE TABLE IF NOT EXISTS wakes (
                ms INTEGER PRIMARY KEY
            );
            """

        exec
            conn
            """
            CREATE TABLE IF NOT EXISTS metadata (
                key TEXT NOT NULL PRIMARY KEY,
                value TEXT NOT NULL
            );
            """

        use cmd = conn.CreateCommand()
        cmd.CommandText <- "INSERT OR IGNORE INTO metadata(key, value) VALUES ('schema_version', '1');"
        cmd.ExecuteNonQuery() |> ignore

    let private fileBackedAuthorityArtifacts (dir: string) =
        [ Path.Combine(dir, "ledger.jsonl")
          Path.Combine(dir, "snapshot.json")
          Path.Combine(dir, "outbox")
          Path.Combine(dir, "wakes") ]
        |> List.filter (fun path -> File.Exists path || Directory.Exists path)

    let private sqliteWalSidecars (dir: string) =
        [ statePath dir + "-wal"; statePath dir + "-shm" ] |> List.filter File.Exists

    let init (dir: string) =
        Directory.CreateDirectory dir |> ignore

        let dbPath = statePath dir
        let creating = not (File.Exists dbPath)

        match fileBackedAuthorityArtifacts dir with
        | [] -> ()
        | found ->
            failwithf
                "file-backed store authority found beside SQLite store path: %s — migrate it explicitly or choose a new store"
                (String.concat ", " found)

        match sqliteWalSidecars dir with
        | [] -> ()
        | found ->
            failwithf
                "SQLite WAL sidecar authority found beside state.sqlite: %s — checkpoint or migrate it explicitly before running"
                (String.concat ", " found)

        if creating then
            ()
        elif FileInfo(dbPath).Length = 0L then
            failwithf "state.sqlite at %s is empty (corruption) — refusing to initialize it as a fresh store" dbPath

        use conn = openConnection dir
        useRollbackJournal conn
        if creating then ensureSchema conn else validateSchema conn

        for child in [ "memory"; "blobs"; "logs" ] do
            Directory.CreateDirectory(Path.Combine(dir, child)) |> ignore

    // ---- store lock: one process per store (single-writer safety) ----
    //
    // Hold an exclusive OS handle on <dir>/lock for the process's life; a second process on the same store gets None
    // and must refuse to run. The OS releases the handle on exit OR crash, so there is no stale-lock problem. Caller
    // keeps the returned handle alive (a dropped/GC'd handle would release the lock).
    let acquireLock (dir: string) : IDisposable option =
        Directory.CreateDirectory dir |> ignore

        try
            Some(
                new FileStream(Path.Combine(dir, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                :> IDisposable
            )
        with _ ->
            None

    // ---- event log (append-only commits) ----

    let private insertEvent (conn: SqliteConnection) (tx: SqliteTransaction) seq ts event =
        requireNextEventSeq conn tx seq
        use cmd = conn.CreateCommand()
        cmd.Transaction <- tx
        cmd.CommandText <- "INSERT INTO events(seq, ts, event_json) VALUES (@seq, @ts, @event_json);"
        parameter cmd "@seq" (int64 seq)
        parameter cmd "@ts" ts
        parameter cmd "@event_json" (Json.serialize event)
        cmd.ExecuteNonQuery() |> ignore

    let appendEvent (dir: string) (seq: int) (ts: int64) (event: Event) =
        use conn = openConnection dir
        use tx = conn.BeginTransaction()
        insertEvent conn tx seq ts event
        tx.Commit()

    let readLedgerAfter (dir: string) (watermark: int) : LedgerRecord list =
        if not (File.Exists(statePath dir)) then
            []
        else
            use conn = openConnection dir
            validateEventSequence conn |> ignore
            use cmd = conn.CreateCommand()
            cmd.CommandText <- "SELECT seq, ts, event_json FROM events WHERE seq > @watermark ORDER BY seq;"
            parameter cmd "@watermark" (int64 watermark)
            use reader = cmd.ExecuteReader()
            let records = ResizeArray<LedgerRecord>()
            let mutable expected = watermark + 1

            while reader.Read() do
                let seq = int (reader.GetInt64 0)
                let ts = reader.GetInt64 1
                let eventJson = reader.GetString 2

                if seq <> expected then
                    failwithf
                        "ledger event gap after watermark %d: expected seq %d, found seq %d (corruption)"
                        watermark
                        expected
                        seq

                try
                    records.Add
                        { seq = seq
                          ts = ts
                          event = Json.deserialize<Event> eventJson }
                with ex ->
                    failwithf "unreadable ledger event at seq %d (corruption or unknown schema): %s" seq ex.Message

                expected <- seq + 1

            List.ofSeq records

    // ---- snapshot (current recovery anchor; watermark = the seq it reflects) ----

    let private writeSnapshotTx (conn: SqliteConnection) (tx: SqliteTransaction) watermark state =
        validateSnapshotWatermark conn (Some tx) watermark
        validateState conn.DataSource state
        use cmd = conn.CreateCommand()
        cmd.Transaction <- tx

        cmd.CommandText <-
            """
            INSERT INTO snapshots(id, watermark, state_json)
            VALUES (1, @watermark, @state_json)
            ON CONFLICT(id) DO UPDATE SET
                watermark = excluded.watermark,
                state_json = excluded.state_json;
            """

        parameter cmd "@watermark" (int64 watermark)
        parameter cmd "@state_json" (Json.serialize state)
        cmd.ExecuteNonQuery() |> ignore

    let writeSnapshot (dir: string) (watermark: int) (state: State) =
        use conn = openConnection dir
        use tx = conn.BeginTransaction()
        writeSnapshotTx conn tx watermark state
        tx.Commit()

    let readSnapshot (dir: string) : Snapshot option =
        if not (File.Exists(statePath dir)) then
            None
        else
            use conn = openConnection dir
            validateEventSequence conn |> ignore

            let row =
                use cmd = conn.CreateCommand()
                cmd.CommandText <- "SELECT watermark, state_json FROM snapshots WHERE id = 1;"
                use reader = cmd.ExecuteReader()

                if reader.Read() then
                    Some(int (reader.GetInt64 0), reader.GetString 1)
                else
                    None

            match row with
            | Some(watermark, stateJson) ->
                validateSnapshotWatermark conn None watermark

                try
                    let state = Json.deserialize<State> stateJson
                    validateState (statePath dir) state

                    Some { watermark = watermark; state = state }
                with ex ->
                    failwithf
                        "unreadable snapshot in %s (corruption) — refusing to run rather than replay from zero and redrive pruned commands: %s"
                        (statePath dir)
                        ex.Message
            | None -> None

    // ---- outbox (idempotent durable command staging) ----

    let private putOutboxIfAbsentTx (conn: SqliteConnection) (tx: SqliteTransaction) (e: OutboxEntry) =
        let seq, idx = validateOutboxTarget conn tx e.id
        use cmd = conn.CreateCommand()
        cmd.Transaction <- tx

        cmd.CommandText <-
            """
            INSERT OR IGNORE INTO outbox(id, seq, idx, command_json, status)
            VALUES (@id, @seq, @idx, @command_json, @status);
            """

        parameter cmd "@id" e.id
        parameter cmd "@seq" (int64 seq)
        parameter cmd "@idx" (int64 idx)
        parameter cmd "@command_json" (Json.serialize e.command)
        parameter cmd "@status" (statusText e.status)
        cmd.ExecuteNonQuery() |> ignore

    let putOutboxIfAbsent (dir: string) (e: OutboxEntry) =
        use conn = openConnection dir
        use tx = conn.BeginTransaction()
        putOutboxIfAbsentTx conn tx e
        tx.Commit()

    let updateOutbox (dir: string) (e: OutboxEntry) =
        use conn = openConnection dir
        use tx = conn.BeginTransaction()
        let seq, idx = validateOutboxTarget conn tx e.id
        use cmd = conn.CreateCommand()
        cmd.Transaction <- tx

        cmd.CommandText <-
            """
            INSERT INTO outbox(id, seq, idx, command_json, status)
            VALUES (@id, @seq, @idx, @command_json, @status)
            ON CONFLICT(id) DO UPDATE SET
                seq = excluded.seq,
                idx = excluded.idx,
                command_json = excluded.command_json,
                status = excluded.status;
            """

        parameter cmd "@id" e.id
        parameter cmd "@seq" (int64 seq)
        parameter cmd "@idx" (int64 idx)
        parameter cmd "@command_json" (Json.serialize e.command)
        parameter cmd "@status" (statusText e.status)
        cmd.ExecuteNonQuery() |> ignore
        tx.Commit()

    // Mark an entry Done once its result-bearing event (Reply / ToolResolved / ModelError) is journaled — so a crash before
    // this leaves the entry redrivable, never lost. No-op if absent.
    let markDone (dir: string) (id: string) =
        use conn = openConnection dir
        use tx = conn.BeginTransaction()
        use cmd = conn.CreateCommand()
        cmd.Transaction <- tx
        cmd.CommandText <- "UPDATE outbox SET status = 'Done' WHERE id = @id;"
        parameter cmd "@id" id
        cmd.ExecuteNonQuery() |> ignore
        tx.Commit()

    let readOutbox (dir: string) : OutboxEntry list =
        if not (File.Exists(statePath dir)) then
            []
        else
            use conn = openConnection dir
            use cmd = conn.CreateCommand()
            cmd.CommandText <- "SELECT id, command_json, status FROM outbox ORDER BY seq, idx;"
            use reader = cmd.ExecuteReader()
            let entries = ResizeArray<OutboxEntry>()

            while reader.Read() do
                let id = reader.GetString 0
                let commandJson = reader.GetString 1
                let status = reader.GetString 2 |> parseStatus

                try
                    entries.Add
                        { id = id
                          command = Json.deserialize<Command> commandJson
                          status = status }
                with ex ->
                    failwithf "unreadable outbox entry %s (corruption or unknown schema): %s" id ex.Message

            List.ofSeq entries

    // Drop only `Done` entries whose fold is at-or-below the snapshot watermark: such a fold is never re-folded
    // (recovery is strictly `seq > watermark`), so deletion can't be undone by a replay re-creating the entry.
    // An unconditional delete would let recovery resurrect a done command for redrive (double-dispatch).
    let pruneCompleted (dir: string) (watermark: int) =
        use conn = openConnection dir
        use tx = conn.BeginTransaction()
        use cmd = conn.CreateCommand()
        cmd.Transaction <- tx
        cmd.CommandText <- "DELETE FROM outbox WHERE status = 'Done' AND seq <= @watermark;"
        parameter cmd "@watermark" (int64 watermark)
        cmd.ExecuteNonQuery() |> ignore
        tx.Commit()

    // ---- atomic commit path ----

    let commitFold (dir: string) (seq: int) (ts: int64) (event: Event) (state: State) (commands: Command list) =
        use conn = openConnection dir
        use tx = conn.BeginTransaction()
        insertEvent conn tx seq ts event

        commands
        |> List.iteri (fun idx command ->
            putOutboxIfAbsentTx
                conn
                tx
                { id = sprintf "%d:%d" seq idx
                  command = command
                  status = Queued })

        writeSnapshotTx conn tx seq state
        tx.Commit()

    // ---- armed wakes (scheduled wake occasions; the sole spontaneous trigger — there is no imposed heartbeat) ----

    let armWake (dir: string) (Instant ms) =
        use conn = openConnection dir
        use tx = conn.BeginTransaction()
        use cmd = conn.CreateCommand()
        cmd.Transaction <- tx
        cmd.CommandText <- "INSERT OR IGNORE INTO wakes(ms) VALUES (@ms);"
        parameter cmd "@ms" ms
        cmd.ExecuteNonQuery() |> ignore
        tx.Commit()

    let readWakes (dir: string) : Instant list =
        if not (File.Exists(statePath dir)) then
            []
        else
            use conn = openConnection dir
            use cmd = conn.CreateCommand()
            cmd.CommandText <- "SELECT ms FROM wakes ORDER BY ms;"
            use reader = cmd.ExecuteReader()
            let wakes = ResizeArray<Instant>()

            while reader.Read() do
                wakes.Add(Instant(reader.GetInt64 0))

            List.ofSeq wakes

    let disarmWake (dir: string) (Instant ms) =
        use conn = openConnection dir
        use tx = conn.BeginTransaction()
        use cmd = conn.CreateCommand()
        cmd.Transaction <- tx
        cmd.CommandText <- "DELETE FROM wakes WHERE ms = @ms;"
        parameter cmd "@ms" ms
        cmd.ExecuteNonQuery() |> ignore
        tx.Commit()
