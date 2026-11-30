namespace Galatea.App.Backend

open System
open System.IO
open Microsoft.Data.Sqlite

module internal ChannelDatabase =
    let path directory =
        Path.Combine(directory, "channels.sqlite")

    let connect mode file =
        new SqliteConnection(
            SqliteConnectionStringBuilder(DataSource = file, Mode = mode, Pooling = false, DefaultTimeout = 10)
                .ToString()
        )

    let copy mode source destination =
        let source = path source

        let exists =
            try
                File.GetAttributes source |> ignore
                true
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> false

        if exists then
            let temporary = Path.Combine(destination, Guid.NewGuid().ToString("N") + ".tmp")

            try
                do
                    use from = connect mode source
                    use into = connect SqliteOpenMode.ReadWriteCreate temporary
                    from.Open()
                    into.Open()
                    from.BackupDatabase into

                File.Move(temporary, path destination)
            finally
                File.Delete temporary
                File.Delete(temporary + "-journal")
                File.Delete(temporary + "-wal")
                File.Delete(temporary + "-shm")

    let openStore directory =
        let connection = connect SqliteOpenMode.ReadWriteCreate (path directory)

        try
            connection.Open()

            do
                use transaction = connection.BeginTransaction(deferred = false)
                use command = connection.CreateCommand()
                command.Transaction <- transaction
                command.CommandText <- "PRAGMA user_version;"

                match command.ExecuteScalar() :?> int64 with
                | 3L -> ()
                | 0L
                | 1L
                | 2L ->
                    command.CommandText <-
                        """
                        DROP TABLE IF EXISTS channel_messages;
                        DROP TABLE IF EXISTS channel_members;
                        DROP TABLE IF EXISTS channels;
                        CREATE TABLE IF NOT EXISTS session_profiles (
                            session_id TEXT PRIMARY KEY,
                            profile TEXT,
                            raw_prompt INTEGER NOT NULL CHECK(raw_prompt IN (0, 1))
                        ) STRICT;
                        CREATE TABLE rooms (
                            id TEXT PRIMARY KEY,
                            title TEXT NOT NULL,
                            mode TEXT NOT NULL CHECK(mode IN ('mention','banter')),
                            archived INTEGER NOT NULL DEFAULT 0 CHECK(archived IN (0,1)),
                            created_at INTEGER NOT NULL,
                            updated_at INTEGER NOT NULL
                        ) STRICT;
                        CREATE TABLE room_members (
                            room_id TEXT NOT NULL REFERENCES rooms(id) ON DELETE CASCADE,
                            member_id TEXT PRIMARY KEY,
                            session_id TEXT NOT NULL,
                            handle TEXT NOT NULL COLLATE NOCASE,
                            chat_only INTEGER NOT NULL CHECK(chat_only IN (0,1)),
                            muted INTEGER NOT NULL DEFAULT 0 CHECK(muted IN (0,1)),
                            last_seen_seq INTEGER NOT NULL DEFAULT 0 CHECK(last_seen_seq >= 0),
                            joined_at INTEGER NOT NULL,
                            UNIQUE(room_id, handle), UNIQUE(room_id, session_id)
                        ) STRICT;
                        CREATE INDEX room_session ON room_members(session_id, room_id);
                        CREATE TABLE room_messages (
                            seq INTEGER PRIMARY KEY AUTOINCREMENT,
                            id TEXT NOT NULL UNIQUE,
                            room_id TEXT NOT NULL REFERENCES rooms(id) ON DELETE CASCADE,
                            sender_kind TEXT NOT NULL CHECK(sender_kind IN ('user','agent','system')),
                            member_id TEXT,
                            session_id TEXT,
                            handle TEXT NOT NULL,
                            content TEXT NOT NULL,
                            created_at INTEGER NOT NULL,
                            post_id TEXT UNIQUE,
                            post_digest TEXT,
                            CHECK((post_id IS NULL) = (post_digest IS NULL)),
                            CHECK((sender_kind = 'agent' AND member_id IS NOT NULL AND session_id IS NOT NULL)
                                 OR (sender_kind <> 'agent' AND member_id IS NULL AND session_id IS NULL))
                        ) STRICT;
                        CREATE INDEX room_timeline ON room_messages(room_id, seq);
                        CREATE TABLE staged_sessions (session_id TEXT PRIMARY KEY) STRICT;
                        CREATE TABLE room_deliveries (
                            input_id TEXT PRIMARY KEY,
                            room_id TEXT NOT NULL REFERENCES rooms(id) ON DELETE CASCADE,
                            member_id TEXT NOT NULL,
                            session_id TEXT NOT NULL,
                            batch_id TEXT,
                            through_seq INTEGER CHECK(through_seq >= 0),
                            relay_id TEXT NOT NULL,
                            remaining INTEGER NOT NULL CHECK(remaining BETWEEN 0 AND 6)
                        ) STRICT;
                        CREATE INDEX room_delivery_member ON room_deliveries(member_id, through_seq);
                        CREATE INDEX room_delivery_room ON room_deliveries(room_id);
                        CREATE UNIQUE INDEX one_banter_wake ON room_deliveries(room_id)
                            WHERE batch_id IS NOT NULL AND through_seq IS NOT NULL;
                        PRAGMA user_version = 3;
                        """

                    command.ExecuteNonQuery() |> ignore
                | version -> raise (InvalidDataException($"Unsupported channel store schema version %d{version}."))

                transaction.Commit()

            use settings = connection.CreateCommand()
            settings.CommandText <- "PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA synchronous = FULL;"
            settings.ExecuteNonQuery() |> ignore
            connection
        // boundary: Release an unusable database connection and propagate the startup failure.
        with _ ->
            connection.Dispose()
            reraise ()
