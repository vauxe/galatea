namespace Galatea.Runtime

open Microsoft.Data.Sqlite

module internal Schema =
    // See AGENTS.md#store-compatibility for versioning against compatibility baselines.
    let formatVersion = 11

    let statements =
        [ $"""
          CREATE TABLE metadata (
              id INTEGER PRIMARY KEY CHECK (id = 1),
              next_position INTEGER NOT NULL CHECK (next_position > 0),
              format_version INTEGER NOT NULL DEFAULT %d{formatVersion} CHECK (format_version = %d{formatVersion})
          ) STRICT;
          """
          """
          CREATE TABLE sessions (
              id TEXT PRIMARY KEY NOT NULL,
              root_id TEXT NOT NULL REFERENCES sessions(id),
              assignment_call TEXT UNIQUE REFERENCES calls(id),
              assignment_digest TEXT,
              execution_call TEXT UNIQUE REFERENCES calls(id),
              execution_position INTEGER NOT NULL DEFAULT 0 CHECK (execution_position >= 0),
              report_input TEXT UNIQUE REFERENCES entries(id),
              selector TEXT NOT NULL UNIQUE,
              controls BLOB NOT NULL,
              presentation_epoch TEXT,
              active_turn TEXT REFERENCES entries(id),
              history_path INTEGER NOT NULL REFERENCES conversation_paths(id),
              path_position INTEGER NOT NULL DEFAULT 0 CHECK (path_position >= 0),
              ended INTEGER NOT NULL DEFAULT 0 CHECK (ended IN (0, 1)),
              payload BLOB NOT NULL,
              CHECK ((assignment_call IS NULL AND assignment_digest IS NULL AND report_input IS NULL)
                     OR (assignment_call IS NOT NULL AND assignment_digest IS NOT NULL))
          ) STRICT;
          """
          "CREATE INDEX sessions_pending_report ON sessions(assignment_call) WHERE assignment_call IS NOT NULL AND report_input IS NULL;"
          """
          CREATE TABLE entries (
              id TEXT PRIMARY KEY NOT NULL,
              session_id TEXT NOT NULL REFERENCES sessions(id),
              position INTEGER NOT NULL UNIQUE CHECK (position > 0),
              recorded_at INTEGER NOT NULL DEFAULT (CAST(unixepoch('subsec') * 1000 AS INTEGER)),
              kind TEXT NOT NULL,
              meaning_digest TEXT NOT NULL,
              metadata BLOB NOT NULL,
              payload BLOB,
              consumed_by TEXT REFERENCES calls(id),
              dispatched_by TEXT REFERENCES calls(id),
              retired INTEGER NOT NULL DEFAULT 0 CHECK (retired IN (0, 1)),
              useful INTEGER NOT NULL DEFAULT 1 CHECK (useful IN (0, 1)),
              CHECK (kind <> 'control' OR (retired = 1 AND useful = 0 AND consumed_by IS NULL))
          ) STRICT;
          """
          """
          CREATE TABLE calls (
              id TEXT PRIMARY KEY NOT NULL,
              session_id TEXT NOT NULL REFERENCES sessions(id),
              position INTEGER NOT NULL UNIQUE CHECK (position > 0),
              recorded_at INTEGER NOT NULL DEFAULT (CAST(unixepoch('subsec') * 1000 AS INTEGER)),
              parent_id TEXT REFERENCES calls(id),
              goal_revision INTEGER,
              cancelled INTEGER NOT NULL DEFAULT 0 CHECK (cancelled IN (0, 1, 2)),
              exclusion_key TEXT,
              consumes_slot INTEGER NOT NULL CHECK (consumes_slot IN (0, 1)),
              context_wait INTEGER NOT NULL DEFAULT 0 CHECK (context_wait IN (0, 1)),
              initial_result INTEGER NOT NULL DEFAULT 0 CHECK (initial_result IN (0, 1)),
              kind TEXT NOT NULL CHECK (kind IN ('model', 'tool')),
              state TEXT NOT NULL CHECK (state IN ('admitted', 'running', 'settled', 'blocked')),
              metadata BLOB NOT NULL,
              payload BLOB,
              CHECK (kind = 'tool' OR state IN ('running', 'settled'))
          ) STRICT;
          """
          """
          CREATE TABLE observations (
              id TEXT PRIMARY KEY NOT NULL REFERENCES calls(id),
              position INTEGER NOT NULL UNIQUE CHECK (position > 0),
              recorded_at INTEGER NOT NULL DEFAULT (CAST(unixepoch('subsec') * 1000 AS INTEGER)),
              completed INTEGER NOT NULL CHECK (completed IN (0, 1)),
              charge INTEGER NOT NULL DEFAULT 0 CHECK (charge >= 0),
              context_committed INTEGER NOT NULL DEFAULT 0 CHECK (context_committed IN (0, 1)),
              request_position INTEGER CHECK (request_position > 0),
              purpose TEXT CHECK (purpose IN ('respond', 'compact')),
              metadata BLOB NOT NULL,
              payload BLOB
          ) STRICT;
          """
          """
          CREATE TABLE session_context (
              session_id TEXT NOT NULL REFERENCES sessions(id),
              ordinal INTEGER NOT NULL CHECK (ordinal >= 0),
              input_id TEXT REFERENCES entries(id),
              observation_id TEXT REFERENCES observations(id),
              item_index INTEGER,
              PRIMARY KEY (session_id, ordinal),
              CHECK ((input_id IS NOT NULL AND observation_id IS NULL AND item_index IS NULL)
                     OR (input_id IS NULL AND observation_id IS NOT NULL AND item_index IS NOT NULL AND item_index >= 0))
          ) STRICT;
          """
          """
          CREATE TABLE context_envelopes (
              session_id TEXT NOT NULL REFERENCES sessions(id),
              observation_id TEXT NOT NULL REFERENCES observations(id),
              start_index INTEGER NOT NULL CHECK (start_index >= 0),
              predecessors_removed INTEGER NOT NULL CHECK (predecessors_removed IN (0, 1)),
              PRIMARY KEY (session_id, observation_id)
          ) STRICT;
          """
          """
          CREATE TABLE conversation_paths (
              id INTEGER PRIMARY KEY,
              parent_id INTEGER REFERENCES conversation_paths(id),
              parent_count INTEGER NOT NULL DEFAULT 0 CHECK (parent_count >= 0),
              CHECK ((parent_id IS NULL AND parent_count = 0) OR (parent_id IS NOT NULL AND parent_id < id AND parent_count > 0))
          ) STRICT;
          """
          """
          CREATE TABLE conversation_items (
              path_id INTEGER NOT NULL REFERENCES conversation_paths(id),
              ordinal INTEGER NOT NULL CHECK (ordinal >= 0),
              input_id TEXT REFERENCES entries(id),
              observation_id TEXT REFERENCES observations(id),
              item_index INTEGER,
              turn_start INTEGER CHECK (turn_start IS NULL OR (turn_start >= 0 AND turn_start <= ordinal AND input_id IS NOT NULL)),
              PRIMARY KEY (path_id, ordinal),
              CHECK ((input_id IS NOT NULL AND observation_id IS NULL AND item_index IS NULL)
                     OR (input_id IS NULL AND observation_id IS NOT NULL AND item_index IS NOT NULL AND item_index >= 0))
          ) STRICT;
          """
          "CREATE UNIQUE INDEX history_inputs ON conversation_items(path_id, input_id) WHERE input_id IS NOT NULL;"
          """
          CREATE TABLE content_objects (
              digest TEXT PRIMARY KEY NOT NULL,
              byte_length INTEGER NOT NULL CHECK (byte_length >= 0),
              media_type TEXT NOT NULL,
              position INTEGER NOT NULL UNIQUE CHECK (position > 0),
              recorded_at INTEGER NOT NULL DEFAULT (CAST(unixepoch('subsec') * 1000 AS INTEGER)),
              available INTEGER NOT NULL DEFAULT 1 CHECK (available IN (0, 1))
          ) STRICT;
          """
          """
          CREATE TABLE context_cuts (
              session_id TEXT NOT NULL REFERENCES sessions(id),
              position INTEGER NOT NULL,
              item_count INTEGER NOT NULL CHECK (item_count > 0),
              PRIMARY KEY (session_id, item_count)
          ) STRICT;
          """
          """
          CREATE TABLE record_content (
              record_kind TEXT NOT NULL,
              record_id TEXT NOT NULL,
              digest TEXT NOT NULL,
              PRIMARY KEY (record_kind, record_id, digest)
          ) STRICT;
          """
          "CREATE INDEX record_content_digest ON record_content(digest);"
          """
          CREATE TABLE goals (
              session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id),
              revision INTEGER NOT NULL CHECK (revision > 0),
              source_entry TEXT NOT NULL REFERENCES entries(id),
              state TEXT NOT NULL CHECK (state IN ('active', 'waiting', 'completed', 'failed', 'cancelled')),
              continuation_id TEXT REFERENCES entries(id),
              decision_id TEXT REFERENCES observations(id),
              payload BLOB
          ) STRICT;
          """
          "CREATE INDEX inputs_kind ON entries(session_id, kind, position DESC);"
          "CREATE INDEX sessions_root ON sessions(root_id);"
          "CREATE INDEX inputs_ready ON entries(session_id, position) WHERE consumed_by IS NULL AND retired = 0;"
          "CREATE INDEX calls_session ON calls(session_id, position);"
          "CREATE INDEX calls_ready ON calls(session_id, position) WHERE state = 'admitted';"
          "CREATE UNIQUE INDEX calls_model_running ON calls(session_id) WHERE kind = 'model' AND state = 'running';"
          "CREATE INDEX observations_history ON observations(position) WHERE completed = 1;" ]

    let execute (connection: SqliteConnection) (transaction: SqliteTransaction) text =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- text
        command.ExecuteNonQuery() |> ignore

    let create (connection: SqliteConnection) =
        use transaction = connection.BeginTransaction()

        for statement in statements do
            execute connection transaction statement

        execute connection transaction "INSERT INTO metadata(id, next_position) VALUES (1, 1);"
        transaction.Commit()

    let private catalog (connection: SqliteConnection) =
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT type, name, sql FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name;"

        use reader = command.ExecuteReader()

        [ while reader.Read() do
              yield reader.GetString 0, reader.GetString 1, (reader.GetString(2).Replace("\r\n", "\n")) ]

    let validate (connection: SqliteConnection) =
        use expected = new SqliteConnection("Data Source=:memory:")
        expected.Open()
        create expected

        if catalog connection <> catalog expected then
            Error "Store schema does not match this runtime. No data was migrated or reset."
        else
            use command = connection.CreateCommand()
            command.CommandText <- "SELECT format_version FROM metadata WHERE id = 1;"

            if command.ExecuteScalar() = box (int64 formatVersion) then
                Ok()
            else
                Error "Store format does not match this runtime. No data was migrated or reset."
