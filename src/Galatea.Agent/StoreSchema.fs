namespace Galatea.Agent

module internal StoreSchema =
    let schemaVersion = 2L

    let schema =
        """
        CREATE TABLE sessions (
            id TEXT PRIMARY KEY NOT NULL,
            parent_id TEXT REFERENCES sessions(id),
            root_id TEXT NOT NULL,
            title TEXT,
            selector TEXT,
            head_id TEXT,
            settings TEXT NOT NULL,
            spent TEXT NOT NULL,
            budget INTEGER,
            closed INTEGER NOT NULL DEFAULT 0,
            created_at INTEGER NOT NULL,
            needs_recovery INTEGER NOT NULL DEFAULT 0,
            last_activity_at INTEGER NOT NULL,
            workspace_write INTEGER NOT NULL DEFAULT 0
                CHECK (workspace_write IN (0, 1) AND (workspace_write = 0 OR parent_id IS NOT NULL)),
            first_user_id TEXT
        ) STRICT;
        CREATE INDEX sessions_parent ON sessions(parent_id) WHERE parent_id IS NOT NULL;
        CREATE INDEX sessions_recovery ON sessions(id) WHERE needs_recovery = 1;
        CREATE INDEX sessions_activity ON sessions(closed, last_activity_at DESC);
        CREATE INDEX sessions_open_roots ON sessions(created_at) WHERE closed = 0 AND parent_id IS NULL;
        CREATE TABLE messages (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            id TEXT NOT NULL UNIQUE,
            session_id TEXT NOT NULL REFERENCES sessions(id),
            parent_id TEXT,
            client_id TEXT,
            client_digest TEXT,
            origin_id TEXT,
            queued INTEGER NOT NULL DEFAULT 0,
            kind TEXT NOT NULL,
            has_error INTEGER NOT NULL DEFAULT 0,
            body TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            first_user_id TEXT,
            last_background_id TEXT,
            background_task_id TEXT,
            last_todo_id TEXT DEFAULT NULL,
            UNIQUE (session_id, client_id)
        ) STRICT;
        CREATE INDEX messages_session ON messages(session_id, seq);
        CREATE INDEX messages_session_queued ON messages(session_id, seq) WHERE queued > 0;
        CREATE INDEX messages_queued_user ON messages(session_id, seq) WHERE queued = 1 AND kind = 'user';
        CREATE INDEX messages_session_time ON messages(session_id, created_at) WHERE queued = 0;
        CREATE VIRTUAL TABLE messages_fts USING fts5(body_text, tokenize='trigram');
        CREATE TABLE tasks (
            id TEXT PRIMARY KEY NOT NULL,
            session_id TEXT NOT NULL REFERENCES sessions(id),
            turn_id TEXT NOT NULL REFERENCES messages(id),
            call_id TEXT NOT NULL,
            name TEXT NOT NULL,
            arguments TEXT NOT NULL,
            state TEXT NOT NULL,
            done INTEGER NOT NULL DEFAULT 0,
            output TEXT NOT NULL,
            started_at INTEGER,
            finished_at INTEGER
        ) STRICT;
        CREATE INDEX tasks_session ON tasks(session_id);
        CREATE INDEX tasks_unfinished ON tasks(session_id) WHERE done = 0;
        """
