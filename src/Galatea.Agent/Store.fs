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
      turn: MessageId option
      callId: string
      name: string
      arguments: string
      state: TaskState
      output: FileRef
      startedAt: DateTimeOffset option
      finishedAt: DateTimeOffset option }

/// What recovery does for one Session.
type RecoveryPlan =
    { settle: (TaskId * Outcome) list
      results: (string * Outcome) list
      notices: (TaskId * Part list) list }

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

    static let schemaVersion = 2L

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
            origin_id TEXT,
            queued INTEGER NOT NULL DEFAULT 0,
            body TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            UNIQUE (session_id, client_id)
        ) STRICT;
        CREATE INDEX messages_session ON messages(session_id, seq);
        CREATE TABLE tasks (
            id TEXT PRIMARY KEY NOT NULL,
            session_id TEXT NOT NULL REFERENCES sessions(id),
            turn_id TEXT REFERENCES messages(id),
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

    let transact deferred (body: SqliteTransaction -> 'T) =
        lock gate (fun () ->
            use transaction = connection.BeginTransaction(deferred = deferred)
            let result = body transaction
            transaction.Commit()
            result)

    let read body = transact true body
    let write body = transact false body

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

    let storedMessageColumns = messageColumns + ", seq, queued"

    let readStoredMessage (reader: SqliteDataReader) =
        { sequence = reader.GetInt64 5
          queued = reader.GetInt64 6 <> 0L
          message = readMessage reader }

    let readTask (reader: SqliteDataReader) : TaskRecord =
        { id = TaskId(reader.GetString 0)
          session = SessionId(reader.GetString 1)
          callId = reader.GetString 2
          name = reader.GetString 3
          arguments = reader.GetString 4
          state = Json.read<TaskState> (reader.GetString 5)
          output = FileRef(reader.GetString 6)
          startedAt = integer reader 7 |> Option.map ofUnix
          finishedAt = integer reader 8 |> Option.map ofUnix
          turn = text reader 9 |> Option.map MessageId }

    let taskColumns =
        "id, session_id, call_id, name, arguments, state, output, started_at, finished_at, turn_id"

    let sessionIn transaction (SessionId id) =
        query transaction $"SELECT %s{sessionColumns} FROM sessions WHERE id = @id;" [ "@id", box id ] readSession
        |> List.tryHead

    let logIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{storedMessageColumns} FROM messages WHERE session_id = @session ORDER BY seq;"
            [ "@session", box id ]
            readStoredMessage

    let messagesIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued = 0;"
            [ "@session", box id ]
            readMessage
        |> List.map (fun message -> message.id, message)
        |> Map.ofList

    let insertMessage
        transaction
        (SessionId session)
        parent
        queued
        (client: ClientRequest option)
        origin
        body
        (at: DateTimeOffset)
        =
        let id = newId ()

        let sequence =
            query
                transaction
                "INSERT INTO messages(id, session_id, parent_id, client_id, client_digest, origin_id, queued, body, created_at) VALUES (@id, @session, @parent, @client, @digest, @origin, @queued, @body, @at) RETURNING seq;"
                [ "@id", box id
                  "@session", box session
                  "@parent", optional (parent |> Option.map (fun (MessageId p) -> p))
                  "@client", optional (client |> Option.map _.id)
                  "@digest", optional (client |> Option.map _.digest)
                  "@origin", optional (origin |> Option.map (fun (MessageId id) -> id))
                  "@queued", box (if queued then 1L else 0L)
                  "@body", box (Json.write body)
                  "@at", box (toUnix at) ]
                (fun reader -> reader.GetInt64 0)
            |> List.exactlyOne

        { sequence = sequence
          queued = queued
          message =
            { id = MessageId id
              session = SessionId session
              parent = parent
              at = at
              body = body } }

    let setHead transaction (SessionId session) (MessageId head) =
        execute
            transaction
            "UPDATE sessions SET head_id = @head WHERE id = @id;"
            [ "@head", box head; "@id", box session ]
        |> ignore

    let byClientId transaction (SessionId session) (clientId: string) =
        query
            transaction
            $"SELECT %s{storedMessageColumns}, client_digest FROM messages WHERE session_id = @session AND client_id = @client;"
            [ "@session", box session; "@client", box clientId ]
            (fun reader -> readStoredMessage reader, text reader 7)
        |> List.tryHead

    let moveHead transaction (SessionId id as session) head detached =
        for MessageId message in detached do
            execute
                transaction
                "UPDATE messages SET queued = 0 WHERE id = @id AND session_id = @session AND queued = 1;"
                [ "@id", box message; "@session", box id ]
            |> ignore

        match head with
        | Some message -> setHead transaction session message
        | None ->
            execute transaction "UPDATE sessions SET head_id = NULL WHERE id = @id;" [ "@id", box id ]
            |> ignore

    let appendAfter transaction session parent bodies =
        let mutable head = parent

        let appended =
            [ for body, origin, now in bodies do
                  let message = insertMessage transaction session head false None origin body now
                  head <- Some message.message.id
                  yield message ]

        head |> Option.iter (setHead transaction session)
        appended

    let taskStateIn transaction (TaskId id) =
        query transaction "SELECT state FROM tasks WHERE id = @id;" [ "@id", box id ] (fun reader ->
            Json.read<TaskState> (reader.GetString 0))
        |> List.tryHead

    let setTaskState transaction (TaskId id) state now =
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

    let tasksIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{taskColumns} FROM tasks WHERE session_id = @session ORDER BY rowid;"
            [ "@session", box id ]
            readTask

    let applyRecovery transaction (current: Session) (plan: RecoveryPlan) now =
        for task, outcome in plan.settle do
            setTaskState transaction task (TaskState.Done outcome) now

        let messages =
            [ for callId, outcome in plan.results do
                  MessageBody.Result(callId, TaskReply.Finished outcome), None, now

              if not current.closed then
                  for task, parts in plan.notices do
                      MessageBody.Input(Source.Task task, parts), None, now ]

        if not messages.IsEmpty then
            appendAfter transaction current.id current.head messages |> ignore

    let createSession transaction settings parent title now chosenId =
        let root =
            match parent with
            | None -> Ok None
            | Some parentId ->
                match sessionIn transaction parentId with
                | Some parentSession -> Ok(Some parentSession.root)
                | None -> Error "The parent Session does not exist."

        let chosen =
            match chosenId with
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

            sessionIn transaction (SessionId id) |> Option.get)

    let queueFromAgent transaction child origin parent prompt now =
        let body = MessageBody.Input(Source.Agent parent, [ Part.Text prompt ])
        insertMessage transaction child None true None (Some origin) body now

    let createTask transaction session turn (call: ToolCall) state =
        let id = newId ()
        let output = FileRef(Path.Combine("tasks", id + ".out"))
        let (SessionId sessionText) = session
        let (FileRef outputText) = output

        execute
            transaction
            "INSERT INTO tasks(id, session_id, turn_id, call_id, name, arguments, state, output) VALUES (@id, @session, @turn, @call, @name, @arguments, @state, @output);"
            [ "@id", box id
              "@session", box sessionText
              "@turn", optional (turn |> Option.map (fun (MessageId id) -> id))
              "@call", box call.id
              "@name", box call.name
              "@arguments", box call.arguments
              "@state", box (Json.write state)
              "@output", box outputText ]
        |> ignore

        { id = TaskId id
          session = session
          turn = turn
          callId = call.id
          name = call.name
          arguments = call.arguments
          state = state
          output = output
          startedAt = None
          finishedAt = None }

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

            let checkVersion found =
                if found <> 0L && found <> schemaVersion then
                    raise (
                        InvalidDataException
                            $"Store schema version %d{found} does not match this build (%d{schemaVersion}). No data was changed."
                    )

            use version = connection.CreateCommand()
            version.CommandText <- "PRAGMA user_version;"
            checkVersion (version.ExecuteScalar() :?> int64)

            use pragmas = connection.CreateCommand()

            pragmas.CommandText <-
                "PRAGMA busy_timeout = 10000; PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON;"

            pragmas.ExecuteNonQuery() |> ignore

            do
                use transaction = connection.BeginTransaction(deferred = false)
                version.Transaction <- transaction
                let found = version.ExecuteScalar() :?> int64
                checkVersion found

                if found = 0L then
                    use create = connection.CreateCommand()
                    create.Transaction <- transaction
                    create.CommandText <- schema + $"PRAGMA user_version = %d{schemaVersion};"
                    create.ExecuteNonQuery() |> ignore

                transaction.Commit()

            new Store(directory, connection, shared)
        // boundary: A failed open releases the connection and shared lock before rethrowing.
        with _ ->
            connection.Dispose()
            shared.Dispose()
            reraise ()

    /// Creates a Session. A child shares its parent's root; a missing parent is refused. A caller-chosen `id`
    /// names files, so it must be a plain, unused file name.
    member _.CreateSession
        (settings: Settings, parent: SessionId option, title: string option, now: DateTimeOffset, ?id: SessionId)
        =
        write (fun transaction -> createSession transaction settings parent title now id)

    member internal _.CreateAgentSession(settings, parent, origin, prompt, now) =
        write (fun transaction ->
            createSession transaction settings (Some parent) None now None
            |> Result.map (fun child ->
                queueFromAgent transaction child.id origin parent prompt now |> ignore
                child))

    member _.Session(id) =
        read (fun transaction -> sessionIn transaction id)

    member _.Sessions() =
        read (fun transaction ->
            query transaction $"SELECT %s{sessionColumns} FROM sessions ORDER BY created_at;" [] readSession)

    member _.UpdateSession(SessionId id as session, change: Session -> Session) =
        write (fun transaction ->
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

    member internal _.Bind(SessionId id as session, change: Settings -> Settings) =
        write (fun transaction ->
            match sessionIn transaction session with
            | None -> Error "The Session does not exist."
            | Some current when current.closed -> Error "The Session is closed."
            | Some current ->
                let next = change current.settings

                if
                    next.directory <> current.settings.directory
                    && (tasksIn transaction session
                        |> List.exists (fun task ->
                            match task.state with
                            | TaskState.WaitingForPermission _ -> true
                            | _ -> false))
                then
                    Error "Resolve the open permission prompts before changing the working directory."
                else
                    execute
                        transaction
                        "UPDATE sessions SET settings = @settings WHERE id = @id;"
                        [ "@settings", box (Json.write next); "@id", box id ]
                    |> ignore

                    Ok())

    member internal _.CloseSessions(sessions, ?rewind: SessionId * MessageId option * MessageId list) =
        write (fun transaction ->
            for SessionId id in sessions do
                execute transaction "UPDATE sessions SET closed = 1 WHERE id = @id;" [ "@id", box id ]
                |> ignore

            rewind
            |> Option.iter (fun (session, head, detached) -> moveHead transaction session head detached))

    /// Points the Session at an earlier message and can detach queued reports without deleting them.
    member _.MoveHead(session, head: MessageId option, ?detachQueued: MessageId list) =
        write (fun transaction -> moveHead transaction session head (defaultArg detachQueued []))

    /// Appends a message after the current head and moves the head to it.
    member _.Append(session, body: MessageBody, now: DateTimeOffset) =
        write (fun transaction ->
            let current =
                sessionIn transaction session
                |> Option.defaultWith (fun () -> invalidArg (nameof session) "The Session does not exist.")

            let message =
                insertMessage transaction session current.head false None None body now

            setHead transaction session message.message.id
            message)

    /// Appends a fork's message prefix and advances its head in one transaction.
    member _.AppendBatch(session, messages: Message list) =
        write (fun transaction ->
            let current =
                sessionIn transaction session
                |> Option.defaultWith (fun () -> invalidArg (nameof session) "The Session does not exist.")

            let bodies = messages |> List.map (fun message -> message.body, None, message.at)
            appendAfter transaction session current.head bodies |> ignore)

    member internal _.AppendSummary(session, parent, summary, trailing: Message list, now) =
        write (fun transaction ->
            let copies =
                trailing
                |> List.map (fun message ->
                    let origin =
                        match message.body with
                        | MessageBody.Input(Source.Agent _, _) ->
                            let (MessageId messageId) = message.id

                            query
                                transaction
                                "SELECT origin_id FROM messages WHERE id = @id;"
                                [ "@id", box messageId ]
                                (fun reader -> text reader 0)
                            |> List.tryPick id
                            |> Option.map MessageId
                        | _ -> None

                    message.body, origin, now)

            appendAfter transaction session parent ((MessageBody.Summary summary, None, now) :: copies))

    member internal _.QueueFromAgent(child, origin, parent, prompt, now) =
        write (fun transaction -> queueFromAgent transaction child origin parent prompt now)

    member internal _.AgentInputs(SessionId id) =
        read (fun transaction ->
            query
                transaction
                $"SELECT %s{storedMessageColumns}, origin_id FROM messages WHERE session_id = @session AND client_id IS NULL ORDER BY seq;"
                [ "@session", box id ]
                (fun reader -> readStoredMessage reader, text reader 7 |> Option.map MessageId))

    /// Stores input for the next step boundary and returns its receipt.
    member _.Queue(session, body: MessageBody, now: DateTimeOffset, ?client: ClientRequest) =
        write (fun transaction ->
            match client with
            | None -> Ok(insertMessage transaction session None true None None body now)
            | Some request ->
                match byClientId transaction session request.id with
                | Some(existing, digest) when digest = Some request.digest -> Ok existing
                | Some _ -> Error "This request ID was already used for different content."
                | None -> Ok(insertMessage transaction session None true client None body now))

    /// The message a client request identity produced, with its sequence and content digest.
    member _.Received(session, clientId: string) =
        read (fun transaction -> byClientId transaction session clientId)

    /// Attaches queued input after the head in arrival order and returns it.
    member _.AttachQueued(SessionId id as session) =
        write (fun transaction ->
            let queued =
                query
                    transaction
                    $"SELECT %s{storedMessageColumns} FROM messages WHERE session_id = @session AND queued = 1 ORDER BY seq;"
                    [ "@session", box id ]
                    readStoredMessage

            match queued with
            | [] -> []
            | _ ->
                let mutable head = (sessionIn transaction session |> Option.get).head

                let attached =
                    [ for stored in queued do
                          let (MessageId message) = stored.message.id

                          execute
                              transaction
                              "UPDATE messages SET queued = 0, parent_id = @parent WHERE id = @id;"
                              [ "@parent", optional (head |> Option.map (fun (MessageId p) -> p))
                                "@id", box message ]
                          |> ignore

                          let parent = head
                          head <- Some stored.message.id

                          yield
                              { stored with
                                  queued = false
                                  message = { stored.message with parent = parent } } ]

                setHead transaction session (Option.get head)
                attached)

    member _.HasQueued(SessionId id) =
        read (fun transaction ->
            query
                transaction
                "SELECT 1 FROM messages WHERE session_id = @session AND queued = 1 LIMIT 1;"
                [ "@session", box id ]
                ignore
            |> List.isEmpty
            |> not)

    /// Every attached message of a Session, keyed by ID, for path walks.
    member _.Messages(session) =
        read (fun transaction -> messagesIn transaction session)

    /// Whether an attached message is on the Session's active head-to-root path.
    member _.IsOnBranch(SessionId session, MessageId message) : bool =
        read (fun transaction ->
            query
                transaction
                """WITH RECURSIVE branch(id, parent_id) AS (
                    SELECT m.id, m.parent_id FROM sessions s JOIN messages m ON m.id = s.head_id
                    WHERE s.id = @session AND m.session_id = @session AND m.queued = 0
                    UNION ALL
                    SELECT m.id, m.parent_id FROM branch b JOIN messages m ON m.id = b.parent_id
                    WHERE m.session_id = @session AND m.queued = 0
                )
                SELECT 1 FROM branch WHERE id = @message LIMIT 1;"""
                [ "@session", box session; "@message", box message ]
                ignore
            |> List.isEmpty
            |> not)

    /// The latest arrival sequence, or zero before the first message.
    member _.LatestSequence(SessionId id) =
        read (fun transaction ->
            query
                transaction
                "SELECT seq FROM messages WHERE session_id = @session ORDER BY seq DESC LIMIT 1;"
                [ "@session", box id ]
                (fun reader -> reader.GetInt64 0)
            |> List.tryHead
            |> Option.defaultValue 0L)

    /// Every message of a Session with its sequence, attached or queued, in arrival order.
    member _.Log(id) =
        read (fun transaction -> logIn transaction id)

    /// The Session, its message log, and its tasks from one committed snapshot.
    member _.Observe(id: SessionId) : (Session * StoredMessage list * TaskRecord list) option =
        read (fun transaction ->
            sessionIn transaction id
            |> Option.map (fun session -> session, logIn transaction id, tasksIn transaction id))

    /// The active path of a Session from its latest Summary to its head.
    member _.Path(session) =
        let messages, head =
            read (fun transaction ->
                messagesIn transaction session, sessionIn transaction session |> Option.bind _.head)

        Context.path messages head

    member _.CreateTask(session, call, state, ?turn: MessageId) =
        write (fun transaction -> createTask transaction session turn call state)

    /// Moves a task to a new state, stamping start and finish times. Returns the previous state.
    member _.SetTaskState(id, state, now) =
        write (fun transaction ->
            let previous = taskStateIn transaction id
            setTaskState transaction id state now
            previous)

    member internal _.ApplyRecovery(session, plan, now) =
        write (fun transaction -> applyRecovery transaction (sessionIn transaction session |> Option.get) plan now)

    member internal _.Recover(SessionId id as session, plan, now) =
        write (fun transaction ->
            let current = sessionIn transaction session |> Option.get
            let messages = messagesIn transaction session

            let rec ancestors head path =
                match head |> Option.bind messages.TryFind with
                | Some message -> ancestors message.parent (message :: path)
                | None -> path

            let queuedReports =
                query
                    transaction
                    $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued = 1 ORDER BY seq;"
                    [ "@session", box id ]
                    readMessage
                |> List.filter (fun message ->
                    match message.body with
                    | MessageBody.Input(Source.Task _, _) -> true
                    | _ -> false)

            let path = ancestors current.head [] @ queuedReports
            applyRecovery transaction current (plan (tasksIn transaction session) path) now)

    member _.Task(TaskId id) =
        read (fun transaction ->
            query transaction $"SELECT %s{taskColumns} FROM tasks WHERE id = @id;" [ "@id", box id ] readTask
            |> List.tryHead)

    member _.Tasks(session) =
        read (fun transaction -> tasksIn transaction session)

    /// Deletes a Session, its descendants, and their files. Nothing is deleted automatically.
    member this.Delete(SessionId id) =
        let removed =
            write (fun transaction ->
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
