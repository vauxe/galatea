namespace Galatea.Runtime

open Microsoft.Data.Sqlite

module internal Schema =
    let statements =
        [ """
          CREATE TABLE metadata (
              id INTEGER PRIMARY KEY CHECK (id = 1),
              record_format INTEGER NOT NULL DEFAULT 1 CHECK (record_format = 1),
              next_position INTEGER NOT NULL CHECK (next_position > 0)
          ) STRICT;
          """
          """
          CREATE TABLE sessions (
              id TEXT PRIMARY KEY NOT NULL,
              root_id TEXT NOT NULL REFERENCES sessions(id),
              assignment_call TEXT UNIQUE REFERENCES calls(id),
              principal TEXT NOT NULL,
              channel TEXT NOT NULL,
              selector TEXT NOT NULL,
              controls BLOB NOT NULL,
              presentation_epoch TEXT,
              ended INTEGER NOT NULL DEFAULT 0 CHECK (ended IN (0, 1)),
              payload BLOB NOT NULL,
              UNIQUE (principal, channel, selector)
          ) STRICT;
          """
          """
          CREATE TABLE inputs (
              id TEXT PRIMARY KEY NOT NULL,
              session_id TEXT NOT NULL REFERENCES sessions(id),
              position INTEGER NOT NULL UNIQUE CHECK (position > 0),
              recorded_at INTEGER NOT NULL DEFAULT (CAST(unixepoch('subsec') * 1000 AS INTEGER)),
              kind TEXT NOT NULL,
              meaning_digest TEXT NOT NULL,
              metadata BLOB NOT NULL,
              payload BLOB,
              consumed_by TEXT REFERENCES calls(id),
              retired INTEGER NOT NULL DEFAULT 0 CHECK (retired IN (0, 1)),
              useful INTEGER NOT NULL DEFAULT 1 CHECK (useful IN (0, 1))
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
              cancelled INTEGER NOT NULL DEFAULT 0 CHECK (cancelled IN (0, 1)),
              exclusion_key TEXT,
              eligible_at INTEGER NOT NULL DEFAULT 0,
              context_wait INTEGER NOT NULL DEFAULT 0 CHECK (context_wait IN (0, 1)),
              initial_result INTEGER NOT NULL DEFAULT 0 CHECK (initial_result IN (0, 1)),
              kind TEXT NOT NULL CHECK (kind IN ('model', 'tool', 'reply')),
              state TEXT NOT NULL CHECK (state IN ('admitted', 'running', 'settled', 'blocked')),
              metadata BLOB NOT NULL,
              payload BLOB
          ) STRICT;
          """
          """
          CREATE TABLE attempts (
              id TEXT PRIMARY KEY NOT NULL,
              call_id TEXT NOT NULL REFERENCES calls(id),
              number INTEGER NOT NULL CHECK (number > 0),
              position INTEGER NOT NULL UNIQUE CHECK (position > 0),
              recorded_at INTEGER NOT NULL DEFAULT (CAST(unixepoch('subsec') * 1000 AS INTEGER)),
              completed INTEGER NOT NULL CHECK (completed IN (0, 1)),
              charge INTEGER NOT NULL DEFAULT 0 CHECK (charge >= 0),
              context_committed INTEGER NOT NULL DEFAULT 0 CHECK (context_committed IN (0, 1)),
              request_position INTEGER CHECK (request_position > 0),
              purpose TEXT CHECK (purpose IN ('respond', 'compact')),
              metadata BLOB NOT NULL,
              payload BLOB,
              UNIQUE (call_id, number)
          ) STRICT;
          """
          """
          CREATE TABLE request_context (
              id TEXT PRIMARY KEY NOT NULL,
              parent TEXT REFERENCES request_context(id),
              payload BLOB NOT NULL
          ) STRICT;
          """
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
          CREATE TABLE tool_selections (
              call_id TEXT PRIMARY KEY NOT NULL REFERENCES calls(id),
              session_id TEXT NOT NULL REFERENCES sessions(id),
              position INTEGER NOT NULL UNIQUE,
              contract_keys BLOB NOT NULL
          ) STRICT;
          """
          "CREATE INDEX tool_selections_session ON tool_selections(session_id, position DESC);"
          """
          CREATE TABLE content_access (
              session_id TEXT NOT NULL REFERENCES sessions(id),
              digest TEXT NOT NULL,
              position INTEGER NOT NULL,
              PRIMARY KEY (session_id, digest)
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
          CREATE TABLE deferred_results (
              call_id TEXT PRIMARY KEY NOT NULL REFERENCES calls(id),
              session_id TEXT NOT NULL REFERENCES sessions(id),
              kind TEXT NOT NULL CHECK (kind IN ('timer', 'child')),
              meaning_digest TEXT NOT NULL,
              due_at INTEGER,
              state TEXT NOT NULL CHECK (state IN ('pending', 'delivered', 'cancelled')),
              payload BLOB,
              completion_id TEXT REFERENCES inputs(id)
          ) STRICT;
          """
          "CREATE INDEX deferred_results_due ON deferred_results(session_id, due_at) WHERE state = 'pending';"
          """
          CREATE TABLE goals (
              session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id),
              revision INTEGER NOT NULL CHECK (revision > 0),
              source_input TEXT NOT NULL REFERENCES inputs(id),
              state TEXT NOT NULL CHECK (state IN ('active', 'waiting', 'completed', 'failed', 'cancelled')),
              continuation_id TEXT REFERENCES inputs(id),
              decision_id TEXT REFERENCES attempts(id),
              payload BLOB NOT NULL
          ) STRICT;
          """
          """
          CREATE TABLE check_results (
              attempt_id TEXT UNIQUE REFERENCES attempts(id),
              input_id TEXT UNIQUE REFERENCES inputs(id),
              requirement TEXT NOT NULL,
              version TEXT,
              verdict TEXT NOT NULL CHECK (verdict IN ('pass', 'fail', 'unknown')),
              adapter TEXT NOT NULL,
              CHECK (verdict <> 'pass' OR version IS NOT NULL),
              CHECK ((attempt_id IS NULL) <> (input_id IS NULL))
          ) STRICT;
          """
          """
          CREATE VIEW check_observations AS
              SELECT r.*, a.call_id, a.position FROM check_results r JOIN attempts a ON a.id = r.attempt_id
              UNION ALL
              SELECT r.*, d.call_id, i.position FROM check_results r JOIN inputs i ON i.id = r.input_id JOIN deferred_results d ON d.completion_id = i.id;
          """
          "CREATE INDEX inputs_kind ON inputs(session_id, kind, position DESC);"
          "CREATE INDEX sessions_root ON sessions(root_id);"
          "CREATE INDEX inputs_ready ON inputs(session_id, position) WHERE consumed_by IS NULL AND retired = 0;"
          "CREATE INDEX calls_session ON calls(session_id, position);"
          "CREATE INDEX calls_ready ON calls(session_id, position) WHERE state = 'admitted';"
          "CREATE UNIQUE INDEX attempts_running ON attempts(call_id) WHERE completed = 0;"
          "CREATE INDEX attempts_history ON attempts(position) WHERE completed = 1;" ]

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

        if catalog connection = catalog expected then
            Ok()
        else
            Error "Store schema or record format does not match this runtime. No data was migrated or reset."
