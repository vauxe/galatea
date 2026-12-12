namespace Galatea.Agent

module internal StoreSchema =
    let schemaVersion = 10L

    let auxiliaryIndexes =
        """CREATE INDEX IF NOT EXISTS tasks_turn ON tasks(turn_id);
           CREATE INDEX IF NOT EXISTS worktrees_owner ON worktrees(owner_session_id);
           CREATE INDEX IF NOT EXISTS tasks_status ON tasks(session_id,id) WHERE done=0;
           CREATE INDEX IF NOT EXISTS sessions_status ON sessions(root_id, CASE WHEN parent_id IS NULL THEN '' ELSE id END) WHERE closed=0;
           CREATE INDEX IF NOT EXISTS sessions_listing ON sessions(closed,last_activity_at DESC,id);
           CREATE INDEX IF NOT EXISTS sessions_supplementary ON sessions(id) WHERE id GLOB '*[𐀀-􏿿]*';"""

    let schema =
        """
        CREATE TABLE store_identity (
            singleton INTEGER PRIMARY KEY CHECK(singleton=1),
            id TEXT NOT NULL
        ) STRICT;
        INSERT INTO store_identity VALUES (1, lower(hex(randomblob(16))));
        CREATE TABLE retired_commands (
            id TEXT PRIMARY KEY NOT NULL,
            input_id TEXT UNIQUE,
            attempts INTEGER NOT NULL
        ) STRICT;
        CREATE TABLE sessions (
            id TEXT PRIMARY KEY NOT NULL,
            parent_id TEXT REFERENCES sessions(id),
            root_id TEXT NOT NULL,
            origin_turn_id TEXT,
            title TEXT,
            selector TEXT,
            head_id TEXT,
            settings TEXT NOT NULL,
            worktree_id TEXT REFERENCES worktrees(id),
            workspace_path TEXT,
            workspace_access TEXT CHECK(workspace_access IN ('read_only', 'read_write')),
            extra_dirs TEXT NOT NULL DEFAULT '[]',
            spent TEXT NOT NULL,
            budget INTEGER,
            closed INTEGER NOT NULL DEFAULT 0,
            auto_close INTEGER NOT NULL DEFAULT 0 CHECK(auto_close IN (0, 1)),
            created_at INTEGER NOT NULL,
            parent_reported_id TEXT,
            needs_recovery INTEGER NOT NULL DEFAULT 0,
            last_activity_at INTEGER NOT NULL,
            first_user_id TEXT,
            activated_tools TEXT NOT NULL DEFAULT '[]',
            needs_binding INTEGER NOT NULL DEFAULT 0 CHECK(needs_binding IN (0,1)),
            CHECK(NOT (worktree_id IS NOT NULL AND workspace_path IS NOT NULL)),
            CHECK((workspace_access IS NULL) = (worktree_id IS NULL AND workspace_path IS NULL)),
            CHECK(workspace_access IS NOT NULL OR extra_dirs = '[]')
        ) STRICT;
        CREATE INDEX sessions_worktree ON sessions(worktree_id);
        CREATE INDEX sessions_parent ON sessions(parent_id) WHERE parent_id IS NOT NULL;
        CREATE INDEX sessions_recovery ON sessions(id) WHERE needs_recovery = 1;
        CREATE INDEX sessions_activity ON sessions(closed, last_activity_at DESC);
        CREATE INDEX sessions_open_roots ON sessions(created_at) WHERE closed = 0 AND parent_id IS NULL;
        CREATE TABLE session_cleanup (
            id TEXT PRIMARY KEY NOT NULL
        ) STRICT;
        CREATE TABLE messages (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            id TEXT NOT NULL UNIQUE,
            session_id TEXT NOT NULL REFERENCES sessions(id),
            parent_id TEXT,
            client_id TEXT,
            client_digest TEXT,
            non_interactive INTEGER NOT NULL DEFAULT 0 CHECK(non_interactive IN (0, 1)),
            origin_id TEXT,
            queued INTEGER NOT NULL DEFAULT 0 CHECK(queued IN (0, 1)),
            kind TEXT NOT NULL,
            has_error INTEGER NOT NULL DEFAULT 0,
            body TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            first_user_id TEXT,
            last_background_id TEXT,
            background_task_id TEXT,
            last_todo_id TEXT DEFAULT NULL,
            run_state TEXT CHECK(run_state IN ('queued','held','active','private','answered','failed','interrupted','cancelled')),
            answer_id TEXT,
            attempts INTEGER NOT NULL DEFAULT 0 CHECK(attempts >= 0),
            report_to TEXT REFERENCES sessions(id) ON DELETE SET NULL,
            CHECK(run_state IS NULL OR (run_state='private' AND kind IN ('peer','task') AND queued=0) OR (kind='user' AND client_id IS NOT NULL
                AND (run_state IN ('queued','held')) = queued)),
            CHECK((run_state IS 'answered') = (answer_id IS NOT NULL))
        ) STRICT;
        CREATE UNIQUE INDEX messages_command ON messages(client_id) WHERE client_id IS NOT NULL;
        CREATE UNIQUE INDEX messages_answer ON messages(answer_id) WHERE answer_id IS NOT NULL;
        CREATE INDEX messages_fork_answer ON messages(origin_id,seq) WHERE kind='assistant' AND origin_id IS NOT NULL;
        CREATE UNIQUE INDEX messages_active_run ON messages(session_id) WHERE run_state IN ('active','private');
        CREATE INDEX messages_reports ON messages(report_to,seq) WHERE report_to IS NOT NULL;
        CREATE INDEX messages_queued_run ON messages(session_id,seq) WHERE run_state IN ('queued','held');
        CREATE INDEX messages_session ON messages(session_id, seq);
        CREATE INDEX messages_session_queued ON messages(session_id, seq) WHERE queued = 1;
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
            facts TEXT,
            started_at INTEGER,
            finished_at INTEGER,
            opaque_write INTEGER NOT NULL DEFAULT 0 CHECK(opaque_write IN (0,1)),
            report_reserved INTEGER NOT NULL DEFAULT 0 CHECK(report_reserved IN (0,1) AND report_reserved+done<=1)
        ) STRICT;
        CREATE INDEX tasks_session ON tasks(session_id);
        CREATE INDEX tasks_unfinished ON tasks(session_id) WHERE done = 0;
        -- A claim must outlive deletion of its issuing Session and task.
        CREATE TABLE edit_claims (
            task_id TEXT PRIMARY KEY NOT NULL,
            session_id TEXT NOT NULL,
            path TEXT UNIQUE NOT NULL
        ) STRICT;
        CREATE TABLE worktree_apply (
            singleton INTEGER PRIMARY KEY CHECK(singleton=1),
            claim_id TEXT NOT NULL UNIQUE,
            worktree_id TEXT NOT NULL REFERENCES worktrees(id),
            target TEXT NOT NULL
        ) STRICT;
        CREATE TABLE worktrees (
            id TEXT PRIMARY KEY NOT NULL,
            owner_session_id TEXT REFERENCES sessions(id) ON DELETE SET NULL,
            repo_root TEXT NOT NULL,
            path TEXT NOT NULL,
            base_commit TEXT NOT NULL,
            state TEXT NOT NULL CHECK(state IN ('creating', 'active', 'sealed', 'reclaim_pending', 'reclaimed')),
            diff_summary TEXT,
            created_at INTEGER NOT NULL,
            updated_at INTEGER NOT NULL
        ) STRICT;

        CREATE INDEX worktrees_updated ON worktrees(updated_at DESC,id);
        CREATE UNIQUE INDEX worktrees_live_path ON worktrees(path) WHERE state <> 'reclaimed';

        CREATE TABLE groups (
            id TEXT PRIMARY KEY NOT NULL,
            title TEXT NOT NULL,
            agent_hops INTEGER NOT NULL DEFAULT 0 CHECK(agent_hops >= 0),
            archived INTEGER NOT NULL DEFAULT 0 CHECK(archived IN (0, 1)),
            created_at INTEGER NOT NULL,
            updated_at INTEGER NOT NULL
        ) STRICT;

        CREATE TABLE group_positions (
            group_id TEXT PRIMARY KEY NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
            last_position INTEGER NOT NULL CHECK(last_position >= 0),
            last_speaker_position INTEGER CHECK(last_speaker_position >= 0)
        ) STRICT;

        CREATE TABLE group_members (
            group_id TEXT NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
            session_id TEXT NOT NULL UNIQUE REFERENCES sessions(id) ON DELETE CASCADE,
            handle TEXT NOT NULL COLLATE NOCASE,
            position INTEGER NOT NULL CHECK(position >= 0),
            is_coordinator INTEGER NOT NULL DEFAULT 0 CHECK(is_coordinator IN (0, 1)),
            muted INTEGER NOT NULL DEFAULT 0 CHECK(muted IN (0, 1)),
            delivered_seq INTEGER NOT NULL DEFAULT 0 CHECK(delivered_seq >= 0),
            joined_at INTEGER NOT NULL,
            PRIMARY KEY (group_id, session_id),
            UNIQUE (group_id, handle),
            UNIQUE (group_id, position)
        ) STRICT;
        CREATE UNIQUE INDEX one_coordinator_per_group ON group_members(group_id) WHERE is_coordinator = 1;

        CREATE TABLE group_messages (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            id TEXT NOT NULL UNIQUE,
            group_id TEXT NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
            sender_kind TEXT NOT NULL CHECK(sender_kind IN ('user', 'agent', 'system')),
            session_id TEXT,
            handle TEXT NOT NULL,
            content TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            post_id TEXT UNIQUE,
            post_digest TEXT,
            CHECK((post_id IS NULL) = (post_digest IS NULL)),
            CHECK((sender_kind = 'agent' AND session_id IS NOT NULL)
               OR (sender_kind <> 'agent' AND session_id IS NULL))
        ) STRICT;

        CREATE TABLE group_wakes (
            input_id TEXT PRIMARY KEY NOT NULL,
            group_id TEXT NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
            session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            kind TEXT NOT NULL CHECK(kind IN ('parallel', 'continue')),
            held INTEGER NOT NULL DEFAULT 0 CHECK(held IN (0,1)),
            trigger_seq INTEGER NOT NULL DEFAULT 0 CHECK(trigger_seq >= 0),
            attached_seq INTEGER CHECK(attached_seq >= 0),
            created_at INTEGER NOT NULL,
            FOREIGN KEY (group_id, session_id) REFERENCES group_members(group_id, session_id) ON DELETE CASCADE
        ) STRICT;
        CREATE INDEX group_wakes_session ON group_wakes(session_id, created_at);
        CREATE INDEX group_wakes_by_group ON group_wakes(group_id);

        CREATE INDEX group_timeline ON group_messages(group_id, seq);
        """
