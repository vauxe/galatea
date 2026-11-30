namespace Galatea.App.Backend

open System
open System.IO
open Microsoft.Data.Sqlite
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Protocol

type internal SessionProfile =
    { name: string option; rawPrompt: bool }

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

/// One connection owns channel facts. Every read of a snapshot and every write uses a transaction.
type internal ChannelStore private (connection: SqliteConnection) =
    let gate = obj ()

    let transaction write body =
        lock gate (fun () ->
            use transaction = connection.BeginTransaction(deferred = not write)
            let value = body transaction
            transaction.Commit()
            value)

    let command (transaction: SqliteTransaction) sql (parameters: (string * (obj | null)) list) =
        let command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            command.Parameters.AddWithValue(name, value) |> ignore

        command

    let query transaction sql parameters read =
        use command = command transaction sql parameters
        use reader = command.ExecuteReader()

        [ while reader.Read() do
              yield read reader ]

    let execute transaction sql parameters =
        use command = command transaction sql parameters
        command.ExecuteNonQuery() |> ignore

    let now () =
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

    let parameter name value = name, box value

    let optional name value =
        name, (value |> Option.map box |> Option.defaultValue DBNull.Value)

    let id channel = parameter "@channel" channel

    let actor value =
        ChannelActorKind.parse value
        |> Result.defaultWith (fun _ -> invalidOp "Unknown channel actor kind in storage.")

    let kind value =
        ChannelKind.parse value
        |> Result.defaultWith (fun _ -> invalidOp "Unknown channel kind in storage.")

    let readMember (reader: SqliteDataReader) =
        { actor_kind = actor (reader.GetString 0)
          actor_id = reader.GetString 1
          handle = reader.GetString 2
          muted = reader.GetBoolean 3
          last_seen_seq = reader.GetInt64 4
          joined_at = reader.GetInt64 5
          state = None
          question = None }

    let readMessage channel (reader: SqliteDataReader) =
        let sender = actor (reader.GetString 2)
        let senderId = reader.GetString 3

        let mentions =
            StrictJson.decode<string list> (reader.GetString 6)
            |> Result.defaultWith (fun detail -> raise (InvalidDataException detail))

        { channel_id = channel
          seq = reader.GetInt64 0
          id = reader.GetString 1
          sender_kind = sender
          sender_id = senderId
          session_id =
            if sender = ChannelActorKind.Session then
                Some senderId
            else
                None
          handle = reader.GetString 4
          content = reader.GetString 5
          mentions = mentions
          created_at = reader.GetInt64 7 }

    let members transaction channel =
        query
            transaction
            "SELECT actor_kind, actor_id, handle, muted, last_seen_seq, joined_at FROM channel_members
             WHERE channel_id = @channel ORDER BY joined_at, handle COLLATE NOCASE;"
            [ id channel ]
            readMember

    let snapshot transaction channel =
        let snapshots =
            query transaction "SELECT kind, title, ttl_budget, archived, created_at, updated_at,
                 COALESCE((SELECT MAX(seq) FROM channel_messages WHERE channel_id = @channel), 0),
                 coordinator FROM channels WHERE id = @channel;" [ id channel ] (fun reader ->
                { channel_id = channel
                  kind = kind (reader.GetString 0)
                  title = reader.GetString 1
                  ttl_budget = reader.GetInt32 2
                  archived = reader.GetBoolean 3
                  created_at = reader.GetInt64 4
                  updated_at = reader.GetInt64 5
                  latest_seq = reader.GetInt64 6
                  coordinator = if reader.IsDBNull 7 then None else Some(reader.GetString 7)
                  members = [] })

        snapshots
        |> List.tryHead
        |> Option.map (fun row ->
            { row with
                members = members transaction channel })

    let touch transaction channel stamp =
        execute
            transaction
            "UPDATE channels SET updated_at = @now WHERE id = @channel;"
            [ id channel; parameter "@now" stamp ]

    let insertMember transaction channel stamp (member_: ChannelMember) =
        execute
            transaction
            "INSERT INTO channel_members(channel_id, actor_kind, actor_id, handle, last_seen_seq, joined_at)
             VALUES (@channel, @kind, @actor, @handle, 0, @now);"
            [ id channel
              parameter "@kind" member_.actor_kind.key
              parameter "@actor" member_.actor_id
              parameter "@handle" member_.handle
              parameter "@now" stamp ]

    let insertChannel
        transaction
        channel
        (channelKind: ChannelKind)
        title
        ttl
        coordinator
        stamp
        (entries: ChannelMember list)
        =
        execute
            transaction
            "INSERT INTO channels(id, kind, title, ttl_budget, coordinator, created_at, updated_at)
             VALUES (@channel, @kind, @title, @ttl, @coordinator, @now, @now);"
            [ id channel
              parameter "@kind" channelKind.key
              parameter "@title" title
              parameter "@ttl" ttl
              optional "@coordinator" coordinator
              parameter "@now" stamp ]

        entries |> List.iter (insertMember transaction channel stamp)

    let affected transaction session =
        query
            transaction
            "SELECT channel_id FROM channel_members WHERE actor_kind = 'session' AND actor_id = @actor ORDER BY channel_id;"
            [ parameter "@actor" session ]
            (fun reader -> reader.GetString 0)

    let messageColumns =
        "seq, id, sender_kind, sender_id, sender_handle, content, mentions, created_at"

    let append
        tx
        channel
        (senderKind: ChannelActorKind)
        sender
        handle
        content
        (mentions: string list)
        (client: ClientRequest option)
        =
        let stamp = now ()
        let messageId = Guid.NewGuid().ToString("N")

        let message =
            query
                tx
                ("INSERT INTO channel_messages(id, channel_id, sender_kind, sender_id, sender_handle, content, mentions, created_at, client_id, client_digest)
                  VALUES (@id, @channel, @kind, @actor, @handle, @content, @mentions, @now, @client, @digest)
                  RETURNING "
                 + messageColumns
                 + ";")
                [ id channel
                  parameter "@id" messageId
                  parameter "@kind" senderKind.key
                  parameter "@actor" sender
                  parameter "@handle" handle
                  parameter "@content" content
                  parameter "@mentions" (HostJson.serialize mentions)
                  parameter "@now" stamp
                  optional "@client" (client |> Option.map _.id)
                  optional "@digest" (client |> Option.map _.digest) ]
                (readMessage channel)
            |> List.exactlyOne

        touch tx channel stamp
        message

    member _.Get channel =
        transaction false (fun tx -> snapshot tx channel)

    member _.List(after, limit) =
        transaction false (fun tx ->
            query
                tx
                "SELECT id FROM channels WHERE id > @after ORDER BY id LIMIT @limit;"
                [ parameter "@after" (defaultArg after ""); parameter "@limit" limit ]
                (fun reader -> reader.GetString 0)
            |> List.map (fun channel ->
                snapshot tx channel
                |> Option.defaultWith (fun () -> invalidOp "Expected a stored channel snapshot.")))

    member _.Create(kind, title, ttl, entries, coordinator) =
        transaction true (fun tx ->
            let channel = Guid.NewGuid().ToString("N")
            insertChannel tx channel kind title ttl coordinator (now ()) entries

            snapshot tx channel
            |> Option.defaultWith (fun () -> invalidOp "Expected a stored channel snapshot."))

    member _.EnsureDm(first: ChannelMember, second: ChannelMember, maximumMemberships) =
        transaction true (fun tx ->
            let known =
                query
                    tx
                    "SELECT c.id FROM channels c JOIN channel_members a ON a.channel_id = c.id
                     JOIN channel_members b ON b.channel_id = c.id
                     WHERE c.kind = 'dm' AND a.actor_kind = 'session' AND a.actor_id = @first
                     AND b.actor_kind = 'session' AND b.actor_id = @second
                     ORDER BY c.archived, c.created_at, c.id LIMIT 1;"
                    [ parameter "@first" first.actor_id; parameter "@second" second.actor_id ]
                    (fun reader -> reader.GetString 0)
                |> List.tryHead

            match known with
            | Some channel ->
                Ok(
                    snapshot tx channel
                    |> Option.defaultWith (fun () -> invalidOp "Expected a stored channel snapshot."),
                    false
                )
            | None when
                (affected tx first.actor_id).Length >= maximumMemberships
                || (affected tx second.actor_id).Length >= maximumMemberships
                ->
                Error "A Session is already in 64 channels."
            | None ->
                let channel = Guid.NewGuid().ToString("N")
                let title = first.handle + " / " + second.handle
                insertChannel tx channel ChannelKind.Dm title ChannelLimits.defaultTtl None (now ()) [ first; second ]

                Ok(
                    snapshot tx channel
                    |> Option.defaultWith (fun () -> invalidOp "Expected a stored channel snapshot."),
                    true
                ))

    member _.Update(channel, title, ttl, archived, coordinator: string option option) =
        transaction true (fun tx ->
            execute
                tx
                "UPDATE channels SET title = COALESCE(@title, title), ttl_budget = COALESCE(@ttl, ttl_budget),
                 archived = COALESCE(@archived, archived),
                 coordinator = CASE WHEN @change_coordinator THEN @coordinator ELSE coordinator END, updated_at = @now WHERE id = @channel;"
                [ id channel
                  optional "@title" title
                  optional "@ttl" ttl
                  optional "@archived" archived
                  parameter "@change_coordinator" coordinator.IsSome
                  optional "@coordinator" (Option.flatten coordinator)
                  parameter "@now" (now ()) ]

            snapshot tx channel)

    member _.Delete channel =
        transaction true (fun tx -> execute tx "DELETE FROM channels WHERE id = @channel;" [ id channel ])

    member _.Add(channel: ChannelSnapshot, member_) =
        transaction true (fun tx ->
            let stamp = now ()
            insertMember tx channel.channel_id stamp member_
            touch tx channel.channel_id stamp

            snapshot tx channel.channel_id
            |> Option.defaultWith (fun () -> invalidOp "Expected a stored channel snapshot."))

    member _.Remove(channel, handle) =
        transaction true (fun tx ->
            execute
                tx
                "DELETE FROM channel_members WHERE channel_id = @channel AND handle = @handle COLLATE NOCASE;"
                [ id channel; parameter "@handle" handle ]

            touch tx channel (now ())

            snapshot tx channel
            |> Option.defaultWith (fun () -> invalidOp "Expected a stored channel snapshot."))

    member _.SetMuted(channel, handle, muted) =
        transaction true (fun tx ->
            execute
                tx
                "UPDATE channel_members SET muted = @muted WHERE channel_id = @channel AND handle = @handle COLLATE NOCASE;"
                [ id channel; parameter "@handle" handle; parameter "@muted" muted ]

            touch tx channel (now ())

            snapshot tx channel
            |> Option.defaultWith (fun () -> invalidOp "Expected a stored channel snapshot."))

    member _.RemoveSession(session, deleteBinding) =
        transaction true (fun tx ->
            let channels = affected tx session
            let stamp = now ()

            execute
                tx
                "UPDATE channels SET coordinator = NULL WHERE EXISTS (
                     SELECT 1 FROM channel_members
                     WHERE channel_id = channels.id AND actor_kind = 'session' AND actor_id = @actor
                     AND handle = channels.coordinator COLLATE NOCASE);"
                [ parameter "@actor" session ]

            execute
                tx
                "DELETE FROM channel_members WHERE actor_kind = 'session' AND actor_id = @actor;"
                [ parameter "@actor" session ]

            if deleteBinding then
                execute tx "DELETE FROM session_profiles WHERE session_id = @actor;" [ parameter "@actor" session ]

            channels |> List.iter (fun channel -> touch tx channel stamp)
            channels)

    member _.SessionChannels session =
        transaction false (fun tx -> affected tx session)

    member _.MemberSessions() =
        transaction false (fun tx ->
            query tx "SELECT actor_id FROM channel_members WHERE actor_kind = 'session'
                 UNION SELECT session_id FROM session_profiles;" [] (fun reader -> reader.GetString 0))

    member _.FindHandle(handle, excludeSession) =
        transaction false (fun tx ->
            query
                tx
                "SELECT DISTINCT actor_id FROM channel_members
                 WHERE actor_kind = 'session' AND handle = @handle COLLATE NOCASE AND actor_id <> @exclude LIMIT 2;"
                [ parameter "@handle" handle; parameter "@exclude" excludeSession ]
                (fun reader -> reader.GetString 0))

    member _.Append(channel, senderKind, sender, handle, content, mentions) =
        transaction true (fun tx -> append tx channel senderKind sender handle content mentions None)

    member _.Post
        (channel, client: ClientRequest, content, mentions, sender: ChannelSnapshot -> Result<ChannelMember, string>)
        =
        transaction true (fun tx ->
            let received =
                query
                    tx
                    ("SELECT "
                     + messageColumns
                     + ", client_digest FROM channel_messages WHERE channel_id = @channel AND client_id = @client;")
                    [ id channel; parameter "@client" client.id ]
                    (fun reader -> readMessage channel reader, reader.GetString 8)
                |> List.tryHead

            match received with
            | Some(message, digest) when digest = client.digest -> Ok(message, None)
            | Some _ -> Error "This request ID was already used for different content."
            | None ->
                result {
                    let! row = snapshot tx channel |> ofOption "Channel is unavailable."
                    let! human = sender row

                    let message =
                        append tx channel human.actor_kind human.actor_id human.handle content mentions (Some client)

                    return message, Some(row, human)
                })

    member _.Read(channel, after: int64 option, seqs: int64 list, limit: int) =
        let predicate, parameters =
            match seqs with
            | [] -> "seq > @after", [ parameter "@after" (defaultArg after 0L) ]
            | _ ->
                let parameters =
                    seqs
                    |> List.distinct
                    |> List.mapi (fun index seq -> parameter ("@seq" + string<int> index) seq)

                "seq IN (" + (parameters |> List.map fst |> String.concat ", ") + ")", parameters

        transaction false (fun tx ->
            query
                tx
                ("SELECT "
                 + messageColumns
                 + " FROM channel_messages WHERE channel_id = @channel AND "
                 + predicate
                 + " ORDER BY seq LIMIT @limit;")
                (id channel :: parameter "@limit" limit :: parameters)
                (readMessage channel))

    member _.Recent(channel, after, limit) =
        transaction false (fun tx ->
            query
                tx
                ("SELECT "
                 + messageColumns
                 + " FROM channel_messages
                  WHERE channel_id = @channel AND seq > @after ORDER BY seq DESC LIMIT @limit;")
                [ id channel; parameter "@after" after; parameter "@limit" limit ]
                (readMessage channel)
            |> List.rev)

    member _.Seen(channel, session, through) =
        transaction true (fun tx ->
            execute
                tx
                "UPDATE channel_members SET last_seen_seq = MAX(last_seen_seq, @through)
                 WHERE channel_id = @channel AND actor_kind = 'session' AND actor_id = @actor;"
                [ id channel; parameter "@actor" session; parameter "@through" through ])

    member _.Profile session =
        transaction false (fun tx ->
            query
                tx
                "SELECT profile, raw_prompt FROM session_profiles WHERE session_id = @session;"
                [ parameter "@session" session ]
                (fun reader ->
                    { name = if reader.IsDBNull 0 then None else Some(reader.GetString 0)
                      rawPrompt = reader.GetBoolean 1 })
            |> List.tryHead)

    member _.Profiles(sessions: string list) =
        match sessions with
        | [] -> Map.empty
        | _ ->
            transaction false (fun tx ->
                query
                    tx
                    "SELECT session_id, profile, raw_prompt FROM session_profiles
                     WHERE session_id IN (SELECT value FROM json_each(@sessions));"
                    [ parameter "@sessions" (System.Text.Json.JsonSerializer.Serialize sessions) ]
                    (fun reader ->
                        reader.GetString 0,
                        { name = if reader.IsDBNull 1 then None else Some(reader.GetString 1)
                          rawPrompt = reader.GetBoolean 2 })
                |> Map.ofList)

    member _.BindProfile(session, binding: SessionProfile) =
        transaction true (fun tx ->
            execute
                tx
                "INSERT INTO session_profiles(session_id, profile, raw_prompt) VALUES (@session, @profile, @raw);"
                [ parameter "@session" session
                  optional "@profile" binding.name
                  parameter "@raw" binding.rawPrompt ])

    static member Open directory =
        use initialization =
            ChannelDatabase.connect SqliteOpenMode.ReadWriteCreate (ChannelDatabase.path directory)

        initialization.Open()

        use transaction = initialization.BeginTransaction(deferred = false)
        use command = initialization.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "PRAGMA user_version;"

        match command.ExecuteScalar() :?> int64 with
        | 0L ->
            command.CommandText <-
                """
                CREATE TABLE channels (
                    id TEXT PRIMARY KEY,
                    kind TEXT NOT NULL CHECK(kind IN ('group', 'dm')),
                    title TEXT NOT NULL,
                    ttl_budget INTEGER NOT NULL CHECK(ttl_budget BETWEEN 1 AND 128),
                    coordinator TEXT CHECK(coordinator IS NULL OR kind = 'group'),
                    archived INTEGER NOT NULL DEFAULT 0 CHECK(archived IN (0, 1)),
                    created_at INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL
                ) STRICT;
                CREATE TABLE channel_members (
                    channel_id TEXT NOT NULL REFERENCES channels(id) ON DELETE CASCADE,
                    actor_kind TEXT NOT NULL CHECK(actor_kind IN ('human', 'session')),
                    actor_id TEXT NOT NULL,
                    handle TEXT NOT NULL COLLATE NOCASE,
                    muted INTEGER NOT NULL DEFAULT 0 CHECK(muted IN (0, 1)),
                    last_seen_seq INTEGER NOT NULL CHECK(last_seen_seq >= 0),
                    joined_at INTEGER NOT NULL,
                    PRIMARY KEY(channel_id, actor_kind, actor_id),
                    UNIQUE(channel_id, handle)
                ) STRICT;
                CREATE INDEX channel_actor ON channel_members(actor_kind, actor_id, channel_id);
                CREATE INDEX channel_handle ON channel_members(handle, actor_kind);
                CREATE TABLE channel_messages (
                    seq INTEGER PRIMARY KEY AUTOINCREMENT,
                    id TEXT NOT NULL UNIQUE,
                    channel_id TEXT NOT NULL REFERENCES channels(id) ON DELETE CASCADE,
                    sender_kind TEXT NOT NULL CHECK(sender_kind IN ('human', 'session', 'system')),
                    sender_id TEXT NOT NULL,
                    sender_handle TEXT NOT NULL,
                    content TEXT NOT NULL,
                    mentions TEXT NOT NULL CHECK(json_valid(mentions)),
                    created_at INTEGER NOT NULL,
                    client_id TEXT,
                    client_digest TEXT
                ) STRICT;
                CREATE UNIQUE INDEX channel_client ON channel_messages(channel_id, client_id);
                CREATE INDEX channel_timeline ON channel_messages(channel_id, seq);
                CREATE TABLE session_profiles (
                    session_id TEXT PRIMARY KEY,
                    profile TEXT,
                    raw_prompt INTEGER NOT NULL CHECK(raw_prompt IN (0, 1))
                ) STRICT;
                PRAGMA user_version = 2;
                """

            command.ExecuteNonQuery() |> ignore
        | 1L ->
            command.CommandText <-
                """
                ALTER TABLE channel_messages ADD COLUMN client_id TEXT;
                ALTER TABLE channel_messages ADD COLUMN client_digest TEXT;
                CREATE UNIQUE INDEX channel_client ON channel_messages(channel_id, client_id);
                PRAGMA user_version = 2;
                """

            command.ExecuteNonQuery() |> ignore
        | 2L -> ()
        | version -> raise (InvalidDataException("Unsupported channel store schema version " + string<int64> version))

        transaction.Commit()

        use pragmas = initialization.CreateCommand()
        pragmas.CommandText <- "PRAGMA journal_mode = WAL;"
        pragmas.ExecuteNonQuery() |> ignore

        let connection =
            ChannelDatabase.connect SqliteOpenMode.ReadWrite (ChannelDatabase.path directory)

        try
            connection.Open()
            use settings = connection.CreateCommand()
            settings.CommandText <- "PRAGMA foreign_keys = ON; PRAGMA synchronous = FULL;"
            settings.ExecuteNonQuery() |> ignore
            new ChannelStore(connection)
        // boundary: Release an unusable database connection and propagate the startup failure.
        with _ ->
            connection.Dispose()
            reraise ()

    interface IDisposable with
        member _.Dispose() = lock gate connection.Dispose
