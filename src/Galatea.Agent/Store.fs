namespace Galatea.Agent

open System
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open Microsoft.Data.Sqlite

/// A task record. `output` names the file its output streams to, relative to the Session directory.
type TaskRecord =
    { id: TaskId
      session: SessionId
      callId: string
      name: string
      arguments: string
      state: TaskState
      output: FileRef
      startedAt: DateTimeOffset option
      finishedAt: DateTimeOffset option }

/// A client's request identity and a digest of its content. Redelivering the same identity with the
/// same digest returns the original message; a different digest is a conflict the caller reports.
type ClientRequest = { id: string; digest: string }

/// A message with its storage sequence. Sequences increase in arrival order across the store;
/// queued input has a sequence from its arrival but no place in the tree until it is attached.
type StoredMessage =
    { sequence: int64
      queued: bool
      message: Message }

module internal Json =
    let options =
        let options = JsonSerializerOptions()

        JsonFSharpOptions.Default().WithUnionExternalTag().WithUnionUnwrapFieldlessTags().AddToJsonSerializerOptions
            options

        options

    let write value =
        JsonSerializer.Serialize(value, options)

    let read<'T> (text: string) =
        match JsonSerializer.Deserialize(text, typeof<'T>, options) with
        | null -> raise (JsonException "A stored value is null.")
        | value -> unbox<'T> value

/// Shared persistent storage: the only source of truth for Sessions, messages, and tasks.
/// It holds no policy. Several hosts may open the same directory; each opens its own connection.
type Store private (directory: string, connection: SqliteConnection, shared: FileStream) =
    let gate = obj ()

    static let schemaVersion = 1L

    static let schema =
        """
        CREATE TABLE sessions (
            id TEXT PRIMARY KEY NOT NULL,
            parent_id TEXT REFERENCES sessions(id),
            root_id TEXT NOT NULL,
            title TEXT,
            head_id TEXT,
            settings TEXT NOT NULL,
            spent TEXT NOT NULL,
            budget INTEGER,
            closed INTEGER NOT NULL DEFAULT 0,
            created_at INTEGER NOT NULL
        ) STRICT;
        CREATE INDEX sessions_root ON sessions(root_id);
        CREATE TABLE messages (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            id TEXT NOT NULL UNIQUE,
            session_id TEXT NOT NULL REFERENCES sessions(id),
            parent_id TEXT,
            client_id TEXT,
            client_digest TEXT,
            queued INTEGER NOT NULL DEFAULT 0,
            body TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            UNIQUE (session_id, client_id)
        ) STRICT;
        CREATE INDEX messages_session ON messages(session_id, seq);
        CREATE TABLE tasks (
            id TEXT PRIMARY KEY NOT NULL,
            session_id TEXT NOT NULL REFERENCES sessions(id),
            call_id TEXT NOT NULL,
            name TEXT NOT NULL,
            arguments TEXT NOT NULL,
            state TEXT NOT NULL,
            output TEXT NOT NULL,
            started_at INTEGER,
            finished_at INTEGER
        ) STRICT;
        CREATE INDEX tasks_session ON tasks(session_id);
        """

    static let newId () = Guid.NewGuid().ToString("N")

    static let toUnix (time: DateTimeOffset) = time.ToUnixTimeMilliseconds()

    static let ofUnix (value: int64) =
        DateTimeOffset.FromUnixTimeMilliseconds value

    static let parameter (command: SqliteCommand) (name: string) (value: objnull) =
        command.Parameters.AddWithValue(name, value) |> ignore

    static let optional (value: 'T option) : objnull =
        match value with
        | Some v -> box v
        | None -> box DBNull.Value

    let execute (transaction: SqliteTransaction) sql (parameters: (string * objnull) list) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            parameter command name value

        command.ExecuteNonQuery()

    let query
        (transaction: SqliteTransaction)
        sql
        (parameters: (string * objnull) list)
        (read: SqliteDataReader -> 'T)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            parameter command name value

        use reader = command.ExecuteReader()

        [ while reader.Read() do
              yield read reader ]

    /// Runs `body` in an immediate write transaction, so concurrent hosts serialize through SQLite.
    let transact (body: SqliteTransaction -> 'T) =
        lock gate (fun () ->
            use transaction = connection.BeginTransaction(deferred = false)
            let result = body transaction
            transaction.Commit()
            result)

    let text (reader: SqliteDataReader) (index: int) =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetString index)

    let integer (reader: SqliteDataReader) (index: int) =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetInt64 index)

    let readSession (reader: SqliteDataReader) : Session =
        { id = SessionId(reader.GetString 0)
          parent = text reader 1 |> Option.map SessionId
          root = SessionId(reader.GetString 2)
          title = text reader 3
          head = text reader 4 |> Option.map MessageId
          settings = Json.read<Settings> (reader.GetString 5)
          spent = Json.read<Usage> (reader.GetString 6)
          budget = integer reader 7
          closed = reader.GetInt64 8 <> 0L }

    let sessionColumns =
        "id, parent_id, root_id, title, head_id, settings, spent, budget, closed"

    let readMessage (reader: SqliteDataReader) : Message =
        { id = MessageId(reader.GetString 0)
          session = SessionId(reader.GetString 1)
          parent = text reader 2 |> Option.map MessageId
          at = ofUnix (reader.GetInt64 3)
          body = Json.read<MessageBody> (reader.GetString 4) }

    let messageColumns = "id, session_id, parent_id, created_at, body"

    let readTask (reader: SqliteDataReader) : TaskRecord =
        { id = TaskId(reader.GetString 0)
          session = SessionId(reader.GetString 1)
          callId = reader.GetString 2
          name = reader.GetString 3
          arguments = reader.GetString 4
          state = Json.read<TaskState> (reader.GetString 5)
          output = FileRef(reader.GetString 6)
          startedAt = integer reader 7 |> Option.map ofUnix
          finishedAt = integer reader 8 |> Option.map ofUnix }

    let taskColumns =
        "id, session_id, call_id, name, arguments, state, output, started_at, finished_at"

    let sessionIn transaction (SessionId id) =
        query transaction $"SELECT %s{sessionColumns} FROM sessions WHERE id = @id;" [ "@id", box id ] readSession
        |> List.tryHead

    let insertMessage
        transaction
        (SessionId session)
        parent
        queued
        (client: ClientRequest option)
        body
        (at: DateTimeOffset)
        =
        let id = newId ()

        execute
            transaction
            "INSERT INTO messages(id, session_id, parent_id, client_id, client_digest, queued, body, created_at) VALUES (@id, @session, @parent, @client, @digest, @queued, @body, @at);"
            [ "@id", box id
              "@session", box session
              "@parent", optional (parent |> Option.map (fun (MessageId p) -> p))
              "@client", optional (client |> Option.map _.id)
              "@digest", optional (client |> Option.map _.digest)
              "@queued", box (if queued then 1L else 0L)
              "@body", box (Json.write body)
              "@at", box (toUnix at) ]
        |> ignore

        { id = MessageId id
          session = SessionId session
          parent = parent
          at = at
          body = body }

    let setHead transaction (SessionId session) (MessageId head) =
        execute
            transaction
            "UPDATE sessions SET head_id = @head WHERE id = @id;"
            [ "@head", box head; "@id", box session ]
        |> ignore

    let byClientId transaction (SessionId session) (clientId: string) =
        query
            transaction
            $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND client_id = @client;"
            [ "@session", box session; "@client", box clientId ]
            readMessage
        |> List.tryHead

    member _.Directory = directory

    member _.SessionDirectory(SessionId id) = Path.Combine(directory, "sessions", id)

    /// Opens a store directory, creating it and its schema when absent.
    /// Every host holds a shared lock; exclusive maintenance takes it exclusively.
    static member Open(directory: string) =
        Directory.CreateDirectory directory |> ignore
        Directory.CreateDirectory(Path.Combine(directory, "sessions")) |> ignore
        Directory.CreateDirectory(Path.Combine(directory, "owners")) |> ignore

        let shared =
            new FileStream(
                Path.Combine(directory, "store.lock"),
                FileMode.OpenOrCreate,
                FileAccess.Read,
                FileShare.ReadWrite
            )

        let connection =
            new SqliteConnection(
                SqliteConnectionStringBuilder(DataSource = Path.Combine(directory, "agent.sqlite"), Pooling = false)
                    .ToString()
            )

        try
            connection.Open()

            use pragmas = connection.CreateCommand()

            pragmas.CommandText <-
                "PRAGMA busy_timeout = 10000; PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON;"

            pragmas.ExecuteNonQuery() |> ignore

            do
                use transaction = connection.BeginTransaction(deferred = false)
                use version = connection.CreateCommand()
                version.Transaction <- transaction
                version.CommandText <- "PRAGMA user_version;"

                match version.ExecuteScalar() :?> int64 with
                | 0L ->
                    use create = connection.CreateCommand()
                    create.Transaction <- transaction
                    create.CommandText <- schema + $"PRAGMA user_version = %d{schemaVersion};"
                    create.ExecuteNonQuery() |> ignore
                | found when found = schemaVersion -> ()
                | found ->
                    raise (
                        InvalidDataException
                            $"Store schema version %d{found} does not match this build (%d{schemaVersion}). No data was changed."
                    )

                transaction.Commit()

            new Store(directory, connection, shared)
        // boundary: A failed open releases the connection and shared lock before rethrowing.
        with _ ->
            connection.Dispose()
            shared.Dispose()
            reraise ()

    /// Creates a Session. A child shares its parent's root; a missing parent is refused.
    /// Creates a Session. A child shares its parent's root; a missing parent is refused. A caller-chosen `id`
    /// names files, so it must be a plain, unused file name.
    member _.CreateSession
        (settings: Settings, parent: SessionId option, title: string option, now: DateTimeOffset, ?id: SessionId)
        =
        transact (fun transaction ->
            let root =
                match parent with
                | None -> Ok None
                | Some parentId ->
                    match sessionIn transaction parentId with
                    | Some parentSession -> Ok(Some parentSession.root)
                    | None -> Error "The parent Session does not exist."

            let chosen =
                match id with
                | None -> Ok(newId ())
                | Some(SessionId chosen) when
                    String.IsNullOrWhiteSpace chosen
                    || chosen.Length > 128
                    || chosen.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    || chosen.StartsWith(".", StringComparison.Ordinal)
                    ->
                    Error "A Session ID must be a plain file name."
                | Some(SessionId chosen) when (sessionIn transaction (SessionId chosen)).IsSome ->
                    Error "A Session with that ID already exists."
                | Some(SessionId chosen) -> Ok chosen

            root
            |> Result.bind (fun root -> chosen |> Result.map (fun id -> root, id))
            |> Result.map (fun (root, id) ->

                execute
                    transaction
                    "INSERT INTO sessions(id, parent_id, root_id, title, settings, spent, created_at) VALUES (@id, @parent, @root, @title, @settings, @spent, @at);"
                    [ "@id", box id
                      "@parent", optional (parent |> Option.map (fun (SessionId p) -> p))
                      "@root", box (root |> Option.map (fun (SessionId r) -> r) |> Option.defaultValue id)
                      "@title", optional title
                      "@settings", box (Json.write settings)
                      "@spent", box (Json.write Usage.zero)
                      "@at", box (toUnix now) ]
                |> ignore

                sessionIn transaction (SessionId id) |> Option.get))

    member _.Session(id) =
        transact (fun transaction -> sessionIn transaction id)

    member _.Sessions() =
        transact (fun transaction ->
            query transaction $"SELECT %s{sessionColumns} FROM sessions ORDER BY created_at;" [] readSession)

    member _.UpdateSession(SessionId id as session, change: Session -> Session) =
        transact (fun transaction ->
            match sessionIn transaction session with
            | None -> None
            | Some current ->
                let next = change current

                execute
                    transaction
                    "UPDATE sessions SET title = @title, settings = @settings, spent = @spent, budget = @budget, closed = @closed WHERE id = @id;"
                    [ "@title", optional next.title
                      "@settings", box (Json.write next.settings)
                      "@spent", box (Json.write next.spent)
                      "@budget", optional next.budget
                      "@closed", box (if next.closed then 1L else 0L)
                      "@id", box id ]
                |> ignore

                Some next)

    /// Points the Session at an earlier message: rewind and the start of a fork.
    member _.MoveHead(session, head: MessageId option) =
        transact (fun transaction ->
            match head with
            | Some message -> setHead transaction session message
            | None ->
                let (SessionId id) = session

                execute transaction "UPDATE sessions SET head_id = NULL WHERE id = @id;" [ "@id", box id ]
                |> ignore)

    /// Appends a message after the current head and moves the head to it.
    /// A repeated client ID returns the original message.
    member _.Append(session, body: MessageBody, now: DateTimeOffset, ?client: ClientRequest) =
        transact (fun transaction ->
            match client |> Option.bind (fun c -> byClientId transaction session c.id) with
            | Some existing -> existing
            | None ->
                let current =
                    sessionIn transaction session
                    |> Option.defaultWith (fun () -> invalidArg (nameof session) "The Session does not exist.")

                let message = insertMessage transaction session current.head false client body now
                setHead transaction session message.id
                message)

    /// Stores accepted input that waits for the next step boundary. A repeated client ID returns the original.
    member _.Queue(session, body: MessageBody, now: DateTimeOffset, ?client: ClientRequest) =
        transact (fun transaction ->
            match client |> Option.bind (fun c -> byClientId transaction session c.id) with
            | Some existing -> existing
            | None -> insertMessage transaction session None true client body now)

    /// The message a client request identity produced, with its sequence and content digest.
    member _.Received(SessionId session, clientId: string) =
        transact (fun transaction ->
            query
                transaction
                $"SELECT %s{messageColumns}, seq, queued, client_digest FROM messages WHERE session_id = @session AND client_id = @client;"
                [ "@session", box session; "@client", box clientId ]
                (fun reader ->
                    { sequence = reader.GetInt64 5
                      queued = reader.GetInt64 6 <> 0L
                      message = readMessage reader },
                    text reader 7)
            |> List.tryHead)

    /// Attaches queued input after the head in arrival order and returns it.
    member _.AttachQueued(SessionId id as session) =
        transact (fun transaction ->
            let queued =
                query
                    transaction
                    "SELECT seq, id FROM messages WHERE session_id = @session AND queued = 1 ORDER BY seq;"
                    [ "@session", box id ]
                    (fun reader -> reader.GetInt64 0, reader.GetString 1)

            let mutable head = (sessionIn transaction session |> Option.get).head

            for _, message in queued do
                execute
                    transaction
                    "UPDATE messages SET queued = 0, parent_id = @parent WHERE id = @id;"
                    [ "@parent", optional (head |> Option.map (fun (MessageId p) -> p))
                      "@id", box message ]
                |> ignore

                head <- Some(MessageId message)
                setHead transaction session (MessageId message)

            query
                transaction
                $"SELECT %s{messageColumns} FROM messages WHERE id IN (SELECT value FROM json_each(@ids)) ORDER BY seq;"
                [ "@ids", box (Json.write (queued |> List.map snd)) ]
                readMessage)

    member _.HasQueued(SessionId id) =
        transact (fun transaction ->
            query
                transaction
                "SELECT 1 FROM messages WHERE session_id = @session AND queued = 1 LIMIT 1;"
                [ "@session", box id ]
                ignore
            |> List.isEmpty
            |> not)

    /// Every attached message of a Session, keyed by ID, for path walks.
    member _.Messages(SessionId id) =
        transact (fun transaction ->
            query
                transaction
                $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued = 0;"
                [ "@session", box id ]
                readMessage
            |> List.map (fun message -> message.id, message)
            |> Map.ofList)

    /// Every message of a Session with its sequence, attached or queued, in arrival order.
    member _.Log(SessionId id) =
        transact (fun transaction ->
            query
                transaction
                $"SELECT %s{messageColumns}, seq, queued FROM messages WHERE session_id = @session ORDER BY seq;"
                [ "@session", box id ]
                (fun reader ->
                    { sequence = reader.GetInt64 5
                      queued = reader.GetInt64 6 <> 0L
                      message = readMessage reader }))

    /// The active path of a Session from its latest Summary to its head.
    member this.Path(session) =
        let head = this.Session session |> Option.bind _.head
        Context.path (this.Messages session) head

    member _.CreateTask(session, call: ToolCall, state: TaskState) =
        transact (fun transaction ->
            let id = newId ()
            let output = FileRef(Path.Combine("tasks", id + ".out"))
            let (SessionId sessionText) = session
            let (FileRef outputText) = output

            execute
                transaction
                "INSERT INTO tasks(id, session_id, call_id, name, arguments, state, output) VALUES (@id, @session, @call, @name, @arguments, @state, @output);"
                [ "@id", box id
                  "@session", box sessionText
                  "@call", box call.id
                  "@name", box call.name
                  "@arguments", box call.arguments
                  "@state", box (Json.write state)
                  "@output", box outputText ]
            |> ignore

            { id = TaskId id
              session = session
              callId = call.id
              name = call.name
              arguments = call.arguments
              state = state
              output = output
              startedAt = None
              finishedAt = None })

    /// Moves a task to a new state, stamping start and finish times. Returns the previous state.
    member _.SetTaskState(TaskId id, state: TaskState, now: DateTimeOffset) =
        transact (fun transaction ->
            let previous =
                query transaction "SELECT state FROM tasks WHERE id = @id;" [ "@id", box id ] (fun reader ->
                    Json.read<TaskState> (reader.GetString 0))
                |> List.tryHead

            execute
                transaction
                """UPDATE tasks SET state = @state,
                       started_at = CASE WHEN @running = 1 AND started_at IS NULL THEN @now ELSE started_at END,
                       finished_at = CASE WHEN @done = 1 THEN @now ELSE finished_at END
                   WHERE id = @id;"""
                [ "@state", box (Json.write state)
                  "@running", box (if state = TaskState.Running then 1L else 0L)
                  "@done",
                  box (
                      match state with
                      | TaskState.Done _ -> 1L
                      | _ -> 0L
                  )
                  "@now", box (toUnix now)
                  "@id", box id ]
            |> ignore

            previous)

    member _.Task(TaskId id) =
        transact (fun transaction ->
            query transaction $"SELECT %s{taskColumns} FROM tasks WHERE id = @id;" [ "@id", box id ] readTask
            |> List.tryHead)

    member _.Tasks(SessionId id) =
        transact (fun transaction ->
            query
                transaction
                $"SELECT %s{taskColumns} FROM tasks WHERE session_id = @session ORDER BY rowid;"
                [ "@session", box id ]
                readTask)

    /// Deletes a Session, its descendants, and their files. Nothing is deleted automatically.
    member this.Delete(SessionId id) =
        let removed =
            transact (fun transaction ->
                let ids =
                    query transaction """WITH RECURSIVE tree(id) AS (
                               SELECT @id UNION ALL SELECT s.id FROM sessions s JOIN tree t ON s.parent_id = t.id)
                           SELECT id FROM tree;""" [ "@id", box id ] (fun reader -> reader.GetString 0)

                let json = Json.write ids

                for table in [ "tasks"; "messages" ] do
                    execute
                        transaction
                        $"DELETE FROM %s{table} WHERE session_id IN (SELECT value FROM json_each(@ids));"
                        [ "@ids", box json ]
                    |> ignore

                // Children first, so parent references never dangle.
                for child in List.rev ids do
                    execute transaction "DELETE FROM sessions WHERE id = @id;" [ "@id", box child ]
                    |> ignore

                ids)

        for child in removed do
            let path = this.SessionDirectory(SessionId child)

            if Directory.Exists path then
                Directory.Delete(path, true)

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                connection.Dispose()
                shared.Dispose())
