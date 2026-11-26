namespace Galatea.Agent

open System
open System.IO
open System.Collections.Generic
open Microsoft.Data.Sqlite
open StoreSchema

/// Shared persistent storage for Sessions, messages, and tasks.
type Store
    private (directory: string, writeConnection: SqliteConnection, readConnection: SqliteConnection, shared: FileStream)
    =
    let writeGate = obj ()
    let readGate = obj ()
    let deleting = HashSet<SessionId>()

    static let newId () = Guid.NewGuid().ToString("N")

    static let connect directory mode =
        new SqliteConnection(
            SqliteConnectionStringBuilder(
                DataSource = Path.Combine(directory, "agent.sqlite"),
                Mode = mode,
                Pooling = false,
                DefaultTimeout = 10
            )
                .ToString()
        )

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
        use command = new SqliteCommand(sql, transaction.Connection, transaction)

        for name, value in parameters do
            parameter command name value

        command.ExecuteNonQuery()

    let query
        (transaction: SqliteTransaction)
        sql
        (parameters: (string * objnull) list)
        (read: SqliteDataReader -> 'T)
        =
        use command = new SqliteCommand(sql, transaction.Connection, transaction)

        for name, value in parameters do
            parameter command name value

        use reader = command.ExecuteReader()

        [ while reader.Read() do
              yield read reader ]

    let transact gate (connection: SqliteConnection) deferred (body: SqliteTransaction -> 'T) =
        lock gate (fun () ->
            use transaction = connection.BeginTransaction(deferred = deferred)
            let result = body transaction
            transaction.Commit()
            result)

    let read body =
        transact readGate readConnection true body

    let write body =
        transact writeGate writeConnection false body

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
        let id = SessionId(reader.GetString 0)
        let root = SessionId(reader.GetString 2)
        let selector = text reader 10
        let writable = reader.GetInt64 11

        let lineage =
            match text reader 1 with
            | None when root = id && writable = 0L -> SessionLineage.Root selector
            | Some parent when selector.IsNone && root <> id && (writable = 0L || writable = 1L) ->
                SessionLineage.Child(SessionId parent, root, writable = 1L)
            | _ -> raise (InvalidDataException "Invalid stored Session lineage.")

        { id = id
          lineage = lineage
          title = text reader 3
          head = text reader 4 |> Option.map MessageId
          settings = Json.read<Settings> (reader.GetString 5)
          spent = Json.read<Usage> (reader.GetString 6)
          budget = integer reader 7
          closed = reader.GetInt64 8 <> 0L
          createdAt = ofUnix (reader.GetInt64 9) }

    let sessionColumns =
        "id, parent_id, root_id, title, head_id, settings, spent, budget, closed, created_at, selector, workspace_write"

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
          turn = MessageId(reader.GetString 9)
          callId = reader.GetString 2
          name = reader.GetString 3
          arguments = reader.GetString 4
          state = Json.read<TaskState> (reader.GetString 5)
          output = FileRef(reader.GetString 6)
          startedAt = integer reader 7 |> Option.map ofUnix
          finishedAt = integer reader 8 |> Option.map ofUnix }

    let taskColumns =
        "id, session_id, call_id, name, arguments, state, output, started_at, finished_at, turn_id"

    let sessionIn transaction (SessionId id) =
        query transaction $"SELECT %s{sessionColumns} FROM sessions WHERE id = @id;" [ "@id", box id ] readSession
        |> List.tryHead

    let sessionsIn transaction =
        query transaction $"SELECT %s{sessionColumns} FROM sessions ORDER BY created_at;" [] readSession

    let logIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{storedMessageColumns} FROM messages WHERE session_id = @session ORDER BY seq;"
            [ "@session", box id ]
            readStoredMessage

    let latestSequenceIn transaction (SessionId id) =
        query
            transaction
            "SELECT seq FROM messages WHERE session_id = @session ORDER BY seq DESC LIMIT 1;"
            [ "@session", box id ]
            (fun reader -> reader.GetInt64 0)
        |> List.tryHead
        |> Option.defaultValue 0L

    let messagesIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued = 0;"
            [ "@session", box id ]
            readMessage
        |> List.map (fun message -> message.id, message)
        |> Map.ofList

    let backgroundTaskId =
        function
        | MessageBody.Result(_, TaskReply.Started(TaskId task, _))
        | MessageBody.Input(Source.Task(TaskId task), _) -> Some task
        | _ -> None

    let needsRecovery =
        function
        | MessageBody.Assistant turn -> not turn.calls.IsEmpty
        | MessageBody.Result(_, TaskReply.Started _) -> true
        | _ -> false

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
        let kind = MessageClassification.kind body

        let sequence =
            query
                transaction
                """INSERT INTO messages(id, session_id, parent_id, client_id, client_digest, origin_id, queued,
                       kind, has_error, body, created_at, first_user_id, last_background_id, background_task_id)
                   VALUES (@id, @session, @parent, @client, @digest, @origin, @queued, @kind, @error, @body, @at,
                       coalesce((SELECT first_user_id FROM messages WHERE id = @parent), @firstUser),
                       CASE WHEN @background IS NOT NULL THEN @id
                            ELSE (SELECT last_background_id FROM messages WHERE id = @parent) END,
                       @background) RETURNING seq;"""
                [ "@id", box id
                  "@session", box session
                  "@parent", optional (parent |> Option.map (fun (MessageId p) -> p))
                  "@client", optional (client |> Option.map _.id)
                  "@digest", optional (client |> Option.map _.digest)
                  "@origin", optional (origin |> Option.map (fun (MessageId id) -> id))
                  "@queued", box queued
                  "@kind", box (MessageKind.name kind)
                  "@firstUser", optional (if kind = MessageKind.User then Some id else None)
                  "@background", optional (backgroundTaskId body)
                  "@error", box (MessageClassification.hasError body)
                  "@body", box (Json.write body)
                  "@at", box (toUnix at) ]
                (fun reader -> reader.GetInt64 0)
            |> List.exactlyOne

        execute
            transaction
            "INSERT INTO messages_fts(rowid, body_text) VALUES (@seq, @bodyText);"
            [ "@seq", box sequence; "@bodyText", box (Transcript.formatBody body) ]
        |> ignore

        { sequence = sequence
          queued = queued <> 0L
          message =
            { id = MessageId id
              session = SessionId session
              parent = parent
              at = at
              body = body } }

    let setHead transaction (SessionId session) (message: Message) dirty =
        let (MessageId head) = message.id

        execute
            transaction
            """UPDATE sessions SET head_id = @head, last_activity_at = @at,
                   first_user_id = (SELECT first_user_id FROM messages WHERE id = @head),
                   needs_recovery = max(needs_recovery, @dirty) WHERE id = @id;"""
            [ "@head", box head
              "@at", box (toUnix message.at)
              "@dirty", box (if dirty then 1L else 0L)
              "@id", box session ]
        |> ignore

    let queueMessage transaction (SessionId id as session) queued client origin body now =
        let stored = insertMessage transaction session None queued client origin body now

        execute
            transaction
            """UPDATE sessions SET last_activity_at = @at,
                   needs_recovery = max(needs_recovery, @dirty) WHERE id = @id;"""
            [ "@at", box (toUnix now)
              "@dirty", box (if needsRecovery body then 1L else 0L)
              "@id", box id ]
        |> ignore

        stored

    let byClientId transaction (SessionId session) (clientId: string) =
        query
            transaction
            $"SELECT %s{storedMessageColumns}, client_digest FROM messages WHERE session_id = @session AND client_id = @client;"
            [ "@session", box session; "@client", box clientId ]
            (fun reader -> readStoredMessage reader, text reader 7)
        |> List.tryHead

    let validHead transaction (SessionId id) head =
        head
        |> Option.forall (fun (MessageId message) ->
            query
                transaction
                "SELECT 1 FROM messages WHERE id = @head AND session_id = @session AND queued = 0;"
                [ "@head", box message; "@session", box id ]
                ignore
            |> List.isEmpty
            |> not)

    let invalidHead = "The rewind target must be an attached message in this Session."

    let moveHead transaction (SessionId id as session) head detached =
        if not (validHead transaction session head) then
            invalidArg (nameof head) invalidHead

        for MessageId message in detached do
            execute
                transaction
                "UPDATE messages SET queued = 0 WHERE id = @id AND session_id = @session AND queued = 1;"
                [ "@id", box message; "@session", box id ]
            |> ignore

        // A rewind can expose a call or a background handle whose repair was on the abandoned branch.
        execute
            transaction
            """UPDATE sessions SET head_id = @head,
                   first_user_id = (SELECT first_user_id FROM messages WHERE id = @head),
                   last_activity_at = coalesce(
                       (SELECT created_at FROM messages WHERE id = @head AND session_id = @id), created_at),
                   needs_recovery = CASE
                       WHEN @head IS NOT NULL AND (head_id IS NOT @head OR @detached = 1) THEN 1
                       ELSE needs_recovery END
               WHERE id = @id;"""
            [ "@head", optional (head |> Option.map (fun (MessageId message) -> message))
              "@detached", box (if List.isEmpty detached then 0L else 1L)
              "@id", box id ]
        |> ignore

    let appendAfter transaction session parent bodies =
        let mutable head = parent
        let mutable dirty = false

        let appended =
            [ for body, origin, now in bodies do
                  let message = insertMessage transaction session head 0L None origin body now
                  head <- Some message.message.id
                  dirty <- dirty || needsRecovery body
                  yield message ]

        appended
        |> List.tryLast
        |> Option.iter (fun stored -> setHead transaction session stored.message dirty)

        appended

    let doneFlag =
        function
        | TaskState.Done _ -> 1L
        | _ -> 0L

    let taskStateIn transaction (TaskId id) =
        query transaction "SELECT state FROM tasks WHERE id = @id;" [ "@id", box id ] (fun reader ->
            Json.read<TaskState> (reader.GetString 0))
        |> List.tryHead

    let setTaskState transaction (TaskId id) state now =
        let doneValue = doneFlag state

        execute
            transaction
            """UPDATE tasks SET state = @state, done = @done,
                   started_at = CASE WHEN @running = 1 AND started_at IS NULL THEN @now ELSE started_at END,
                   finished_at = CASE WHEN @done = 1 THEN @now ELSE finished_at END
               WHERE id = @id;"""
            [ "@state", box (Json.write state)
              "@running", box (if state = TaskState.Running then 1L else 0L)
              "@done", box doneValue
              "@now", box (toUnix now)
              "@id", box id ]
        |> ignore

        if doneValue = 0L then
            execute
                transaction
                "UPDATE sessions SET needs_recovery = 1 WHERE needs_recovery = 0 AND id = (SELECT session_id FROM tasks WHERE id = @id);"
                [ "@id", box id ]
            |> ignore

    let tasksIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{taskColumns} FROM tasks WHERE session_id = @session ORDER BY rowid;"
            [ "@session", box id ]
            readTask

    let unfinishedTasksIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{taskColumns} FROM tasks WHERE session_id = @session AND done = 0 ORDER BY rowid;"
            [ "@session", box id ]
            readTask

    let hasUnfinishedIn transaction (SessionId id) =
        query
            transaction
            "SELECT 1 FROM tasks WHERE session_id = @session AND done = 0 LIMIT 1;"
            [ "@session", box id ]
            ignore
        |> List.isEmpty
        |> not

    let branch =
        """WITH RECURSIVE branch(id, parent_id, depth, kind, seq) AS (
            SELECT id, parent_id, 0, kind, seq FROM messages
            WHERE id = CASE WHEN @active = 1 THEN (SELECT head_id FROM sessions WHERE id = @session) ELSE @head END
              AND session_id = @session AND queued = 0
            UNION ALL
            SELECT m.id, m.parent_id, b.depth + 1, m.kind, m.seq
            FROM branch b JOIN messages m ON m.id = b.parent_id
            WHERE (@through_summary = 1 OR b.kind <> 'summary') AND m.session_id = @session AND m.queued = 0
        )"""

    let branchParameters (SessionId id) head throughSummary active =
        [ "@session", box id
          "@head", optional (head |> Option.map (fun (MessageId message) -> message))
          "@through_summary", box (if throughSummary then 1L else 0L)
          "@active", box (if active then 1L else 0L) ]

    let pathIn transaction session head throughSummary active =
        query
            transaction
            (branch
             + """ SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body
                   FROM branch b CROSS JOIN messages m ON m.id = b.id ORDER BY b.depth DESC;""")
            (branchParameters session head throughSummary active)
            readMessage

    let activeBranchIn transaction session =
        pathIn transaction session None true true

    let attachedIn transaction (SessionId session) anchor around =
        let parameters = [ "@session", box session ]

        match anchor with
        | None ->
            query
                transaction
                $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued = 0 ORDER BY seq;"
                parameters
                readMessage
        | Some(MessageId id) ->
            query
                transaction
                ($"""WITH anchor AS (SELECT seq FROM messages WHERE id = @id AND session_id = @session AND queued = 0),
                     preceding AS (SELECT seq FROM messages WHERE session_id = @session AND queued = 0 AND seq < (SELECT seq FROM anchor) ORDER BY seq DESC LIMIT @around),
                     following AS (SELECT seq FROM messages WHERE session_id = @session AND queued = 0 AND seq > (SELECT seq FROM anchor) ORDER BY seq LIMIT @around)
                     SELECT %s{messageColumns} FROM messages WHERE seq IN
                     (SELECT seq FROM preceding UNION ALL SELECT seq FROM anchor UNION ALL SELECT seq FROM following)
                     ORDER BY seq;""")
                (("@id", box id) :: ("@around", box around) :: parameters)
                readMessage

    let queuedIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued > 0 AND queued = 1 ORDER BY seq;"
            [ "@session", box id ]
            readMessage

    let inputPartsPath = "$." + nameof MessageBody.Input + "[1]"

    let previewColumn =
        """(SELECT json_extract(body, @parts) FROM messages WHERE id = coalesce(
                sessions.first_user_id,
                (SELECT id FROM messages WHERE session_id = sessions.id AND queued > 0 AND queued = 1
                 AND kind = 'user' ORDER BY seq LIMIT 1)))"""

    let readSummaryRow (reader: SqliteDataReader) =
        readSession reader, ofUnix (reader.GetInt64 12), (text reader 13 |> Option.map Json.read<Part list>)

    let activeRecoveryMessages transaction (SessionId id) =
        query
            transaction
            ("""WITH RECURSIVE latest(id, parent_id, kind, depth) AS (
                    SELECT m.id, m.parent_id, m.kind, 0 FROM sessions s JOIN messages m ON m.id = s.head_id
                    WHERE s.id = @session
                    UNION ALL
                    SELECT m.id, m.parent_id, m.kind, l.depth + 1 FROM latest l JOIN messages m ON m.id = l.parent_id
                    WHERE l.kind <> 'assistant' AND m.session_id = @session AND m.queued = 0
                )
                SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body
                FROM latest l CROSS JOIN messages m ON m.id = l.id
                WHERE l.kind IN ('assistant', 'result') ORDER BY l.depth DESC;""")
            [ "@session", box id ]
            readMessage

    let hasUnreportedBackgroundTask transaction (SessionId id) =
        query
            transaction
            """WITH RECURSIVE background(parent_id, kind, task_id) AS (
                   SELECT event.parent_id, event.kind, event.background_task_id
                   FROM sessions s JOIN messages head ON head.id = s.head_id
                   JOIN messages event ON event.id = head.last_background_id WHERE s.id = @session
                   UNION ALL
                   SELECT event.parent_id, event.kind, event.background_task_id
                   FROM background b JOIN messages parent ON parent.id = b.parent_id
                   JOIN messages event ON event.id = parent.last_background_id
               ), unreported(task_id) AS (
                   SELECT task_id FROM background WHERE kind = 'result'
                   EXCEPT SELECT task_id FROM background WHERE kind = 'task'
                   EXCEPT SELECT background_task_id FROM messages
                       WHERE session_id = @session AND queued > 0 AND queued = 1 AND kind = 'task'
               )
               SELECT 1 FROM unreported u JOIN tasks t ON t.id = u.task_id
               WHERE t.session_id = @session LIMIT 1;"""
            [ "@session", box id ]
            ignore
        |> List.isEmpty
        |> not

    let lowerMillis (at: DateTimeOffset) =
        let floor = toUnix at
        if ofUnix floor < at then floor + 1L else floor

    let activityRowsIn transaction includeClosed rootsOnly since until =
        let constraints =
            String.concat
                ""
                [ if rootsOnly then
                      " AND parent_id IS NULL"
                  if Option.isSome since then
                      " AND last_activity_at >= @since"
                  if Option.isSome until then
                      " AND last_activity_at <= @until" ]

        let parameters =
            [ yield "@parts", box inputPartsPath
              for at in Option.toList since -> "@since", box (lowerMillis at)
              for at in Option.toList until -> "@until", box (toUnix at) ]

        let openSessions =
            $"SELECT %s{sessionColumns}, last_activity_at, %s{previewColumn} FROM sessions WHERE closed = 0%s{constraints}"

        let sessions =
            if includeClosed then
                openSessions
                + $" UNION ALL SELECT %s{sessionColumns}, last_activity_at, %s{previewColumn} FROM sessions WHERE closed = 1%s{constraints}"
            else
                openSessions

        query transaction (sessions + " ORDER BY last_activity_at DESC;") parameters readSummaryRow

    let metadata unfinishedTasks (session, lastActivityAt, firstUserParts) : SessionSummaryRecord =
        { session = session
          firstUserParts = firstUserParts
          lastActivityAt = lastActivityAt
          unfinishedTasks = unfinishedTasks }

    let unfinishedTasksBySession transaction rows =
        let ids =
            rows
            |> List.map (fun ((session: Session), _, _) -> let (SessionId id) = session.id in id)

        match ids with
        | [] -> Map.empty
        | _ ->
            query
                transaction
                $"SELECT %s{taskColumns} FROM tasks WHERE done = 0 AND session_id IN (SELECT value FROM json_each(@ids)) ORDER BY rowid;"
                [ "@ids", box (Json.write ids) ]
                readTask
            |> List.groupBy _.session
            |> Map.ofList

    let recoveryPlan transaction (current: Session) plan =
        let (SessionId id) = current.id

        let queuedReports =
            query
                transaction
                $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued > 0 AND queued = 1 AND kind = 'task' ORDER BY seq;"
                [ "@session", box id ]
                readMessage

        let path = pathIn transaction current.id current.head true false @ queuedReports
        plan (tasksIn transaction current.id) path

    let isEmpty (plan: RecoveryPlan) =
        plan.settle.IsEmpty && plan.results.IsEmpty && plan.notices.IsEmpty

    let markClean transaction (SessionId id) =
        execute transaction "UPDATE sessions SET needs_recovery = 0 WHERE id = @id;" [ "@id", box id ]
        |> ignore

    let applyRecovery transaction (current: Session) (plan: RecoveryPlan) now =
        for task, outcome in plan.settle do
            setTaskState transaction task (TaskState.Done outcome) now

        let messages =
            [ for callId, reply in plan.results do
                  MessageBody.Result(callId, reply), None, now

              if not current.closed then
                  for task, parts in plan.notices do
                      MessageBody.Input(Source.Task task, parts), None, now ]

        if messages.IsEmpty then
            []
        else
            appendAfter transaction current.id current.head messages

    let createSession transaction settings parent title now chosenId selector workspaceWrite budget =
        let root =
            match parent with
            | None -> Ok None
            | Some _ when Option.isSome selector -> Error "Only a root Session can have a selector."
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
            | Some(SessionId chosen) when
                deleting.Contains(SessionId chosen)
                || (sessionIn transaction (SessionId chosen)).IsSome
                ->
                Error "A Session with that ID already exists."
            | Some(SessionId chosen) -> Ok chosen

        root
        |> Result.bind (fun root -> chosen |> Result.map (fun id -> root, id))
        |> Result.map (fun (root, id) ->

            execute
                transaction
                "INSERT INTO sessions(id, parent_id, root_id, title, selector, settings, spent, budget, created_at, last_activity_at, workspace_write) VALUES (@id, @parent, @root, @title, @selector, @settings, @spent, @budget, @at, @at, @workspaceWrite);"
                [ "@id", box id
                  "@parent", optional (parent |> Option.map (fun (SessionId p) -> p))
                  "@root", box (root |> Option.map (fun (SessionId r) -> r) |> Option.defaultValue id)
                  "@title", optional title
                  "@selector", optional selector
                  "@settings", box (Json.write settings)
                  "@spent", box (Json.write Usage.zero)
                  "@budget", optional budget
                  "@workspaceWrite", box (if workspaceWrite then 1L else 0L)
                  "@at", box (toUnix now) ]
            |> ignore

            sessionIn transaction (SessionId id) |> Option.get)

    let queueFromAgent transaction child origin parent prompt now =
        let body = MessageBody.Input(Source.Agent parent, [ Part.Text prompt ])
        queueMessage transaction child 1L None (Some origin) body now

    let createTask transaction session (MessageId turnId as turn) (call: ToolCall) state =
        let id = newId ()
        let output = FileRef(Path.Combine("tasks", id + ".out"))
        let (SessionId sessionText) = session
        let (FileRef outputText) = output
        let doneValue = doneFlag state

        execute
            transaction
            "INSERT INTO tasks(id, session_id, turn_id, call_id, name, arguments, state, done, output) VALUES (@id, @session, @turn, @call, @name, @arguments, @state, @done, @output);"
            [ "@id", box id
              "@session", box sessionText
              "@turn", box turnId
              "@call", box call.id
              "@name", box call.name
              "@arguments", box call.arguments
              "@state", box (Json.write state)
              "@done", box doneValue
              "@output", box outputText ]
        |> ignore

        if doneValue = 0L then
            execute
                transaction
                "UPDATE sessions SET needs_recovery = 1 WHERE id = @session AND needs_recovery = 0;"
                [ "@session", box sessionText ]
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

        let shared =
            new FileStream(
                Path.Combine(directory, "store.lock"),
                FileMode.OpenOrCreate,
                FileAccess.Read,
                FileShare.ReadWrite
            )

        let writeConnection = connect directory SqliteOpenMode.ReadWriteCreate

        try
            writeConnection.Open()

            let checkVersion found =
                if found <> 0L && found <> schemaVersion then
                    raise (
                        InvalidDataException
                            $"Store schema version %d{found} does not match this build (%d{schemaVersion}). No data was changed."
                    )

            use version = writeConnection.CreateCommand()
            version.CommandText <- "PRAGMA user_version;"
            checkVersion (version.ExecuteScalar() :?> int64)

            use pragmas = writeConnection.CreateCommand()

            pragmas.CommandText <-
                "PRAGMA busy_timeout = 10000; PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON;"

            pragmas.ExecuteNonQuery() |> ignore

            do
                use transaction = writeConnection.BeginTransaction(deferred = false)
                version.Transaction <- transaction
                let found = version.ExecuteScalar() :?> int64
                checkVersion found

                if found = 0L then
                    use create = writeConnection.CreateCommand()
                    create.Transaction <- transaction
                    create.CommandText <- schema + $"PRAGMA user_version = %d{schemaVersion};"
                    create.ExecuteNonQuery() |> ignore

                transaction.Commit()

            let readConnection = connect directory SqliteOpenMode.ReadOnly

            try
                readConnection.Open()

                readConnection.CreateFunction<string, string, bool>(
                    "contains_ordinal_ignore_case",
                    (fun text literal -> text.Contains(literal, StringComparison.OrdinalIgnoreCase)),
                    isDeterministic = true
                )

                use pragmas = readConnection.CreateCommand()
                pragmas.CommandText <- "PRAGMA busy_timeout = 10000; PRAGMA query_only = ON;"
                pragmas.ExecuteNonQuery() |> ignore
                new Store(directory, writeConnection, readConnection, shared)
            with _ ->
                readConnection.Dispose()
                reraise ()
        with _ ->
            try
                writeConnection.Dispose()
            finally
                shared.Dispose()

            reraise ()

    /// Creates a Session. A child shares its parent's root; a missing parent is refused. A caller-chosen `id`
    /// names files, so it must be a plain, unused file name.
    member _.CreateSession
        (
            settings: Settings,
            parent: SessionId option,
            title: string option,
            now: DateTimeOffset,
            ?id: SessionId,
            ?selector: string,
            ?budget: int64
        ) =
        write (fun transaction -> createSession transaction settings parent title now id selector false budget)

    member internal _.CreateAgentSession(settings, parent, origin, prompt, now, workspaceWrite) =
        write (fun transaction ->
            createSession transaction settings (Some parent) None now None None workspaceWrite None
            |> Result.map (fun child ->
                queueFromAgent transaction child.id origin parent prompt now |> ignore
                child))

    member _.Session(id) =
        read (fun transaction -> sessionIn transaction id)

    member _.Sessions() = read sessionsIn

    member _.OpenRootSessions() =
        read (fun transaction ->
            query
                transaction
                $"SELECT %s{sessionColumns} FROM sessions INDEXED BY sessions_open_roots WHERE closed = 0 AND parent_id IS NULL ORDER BY created_at;"
                []
                readSession)

    member _.RecoveryCandidates() =
        read (fun transaction ->
            query transaction $"SELECT %s{sessionColumns} FROM sessions WHERE needs_recovery = 1;" [] readSession)

    member _.DirectChildren(SessionId parent) =
        read (fun transaction ->
            query
                transaction
                $"SELECT %s{sessionColumns} FROM sessions WHERE parent_id = @parent ORDER BY created_at;"
                [ "@parent", box parent ]
                readSession)

    member _.Descendants(SessionId id) =
        read (fun transaction ->
            query
                transaction
                $"""WITH RECURSIVE tree(child) AS (
                    SELECT id FROM sessions WHERE parent_id = @id
                    UNION ALL
                    SELECT s.id FROM tree t JOIN sessions s ON s.parent_id = t.child
                )
                SELECT %s{sessionColumns} FROM tree CROSS JOIN sessions ON id = child;"""
                [ "@id", box id ]
                readSession)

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

    member internal _.AddSpend(SessionId id, usage) =
        write (fun transaction ->
            let targets =
                query
                    transaction
                    """SELECT id, spent FROM sessions
                       WHERE id = @id OR id = (SELECT root_id FROM sessions WHERE id = @id);"""
                    [ "@id", box id ]
                    (fun reader -> reader.GetString 0, Json.read<Usage> (reader.GetString 1))

            for target, spent in targets do
                execute
                    transaction
                    "UPDATE sessions SET spent = @spent WHERE id = @id;"
                    [ "@id", box target; "@spent", box (Json.write (Usage.add spent usage)) ]
                |> ignore)

    member internal _.Bind(SessionId id as session, change: Settings -> Settings) =
        write (fun transaction ->
            match sessionIn transaction session with
            | None -> Error "The Session does not exist."
            | Some current when current.closed -> Error "The Session is closed."
            | Some current ->
                let next = change current.settings

                if current.workspaceWrite && next.directory <> current.settings.directory then
                    Error "A writable child Session is bound to its original workdir."
                elif
                    next.directory <> current.settings.directory
                    && (unfinishedTasksIn transaction session
                        |> List.exists (fun task ->
                            match task.state with
                            | TaskState.WaitingForPermission _
                            | TaskState.Approved -> true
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
    member internal _.MoveHead(session, head: MessageId option, ?detachQueued: MessageId list) =
        write (fun transaction -> moveHead transaction session head (defaultArg detachQueued []))

    /// Appends a message after the current head and moves the head to it.
    member _.Append(session, body: MessageBody, now: DateTimeOffset) =
        write (fun transaction ->
            let current =
                sessionIn transaction session
                |> Option.defaultWith (fun () -> invalidArg (nameof session) "The Session does not exist.")

            appendAfter transaction session current.head [ body, None, now ]
            |> List.exactlyOne)

    member internal _.AppendTurnResults(session, replies, now, ?cancelled, ?notice) =
        write (fun transaction ->
            let current = sessionIn transaction session |> Option.get

            for id in defaultArg cancelled [] do
                setTaskState transaction id (TaskState.Done Outcome.Cancelled) now

            let bodies =
                [ for call, reply in replies do
                      MessageBody.Result(call, reply), None, now
                  for reason in Option.toList notice do
                      MessageBody.Notice reason, None, now ]

            appendAfter transaction session current.head bodies)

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
                $"SELECT %s{storedMessageColumns}, origin_id FROM messages WHERE session_id = @session AND client_id IS NULL AND kind = 'agent' ORDER BY seq;"
                [ "@session", box id ]
                (fun reader -> readStoredMessage reader, text reader 7 |> Option.map MessageId))

    /// Stores input for the next step boundary and returns its receipt.
    member _.Queue(session, body: MessageBody, now: DateTimeOffset, ?client: ClientRequest) =
        write (fun transaction ->
            match client with
            | None -> Ok(queueMessage transaction session 1L None None body now)
            | Some request ->
                match byClientId transaction session request.id with
                | Some(existing, digest) when digest = Some request.digest -> Ok existing
                | Some _ -> Error "This request ID was already used for different content."
                | None -> Ok(queueMessage transaction session 1L client None body now))

    // An unmounted channel receipt cannot attach as ordinary input, including after restart.
    member internal _.QueueIsolated(session, parts, now) =
        write (fun transaction ->
            queueMessage transaction session 2L None None (MessageBody.Input(Source.User, parts)) now)

    member internal _.DiscardIsolatedInputs(?receipt: MessageId) =
        write (fun transaction ->
            let filter, parameters =
                match receipt with
                | Some(MessageId id) -> "queued > 0 AND queued = 2 AND id = @receipt", [ "@receipt", box id ]
                | None -> "queued > 0 AND queued = 2", []

            execute
                transaction
                ("DELETE FROM messages_fts WHERE rowid IN (SELECT seq FROM messages WHERE "
                 + filter
                 + ");")
                parameters
            |> ignore

            execute transaction ("DELETE FROM messages WHERE " + filter + ";") parameters
            |> ignore)

    /// The message a client request identity produced, with its sequence and content digest.
    member _.Received(session, clientId: string) =
        read (fun transaction -> byClientId transaction session clientId)

    /// Attaches queued input after the head in arrival order and returns it.
    member _.AttachQueued(SessionId id as session, ?isolated: MessageId) =
        write (fun transaction ->
            let filter, parameters =
                match isolated with
                | Some(MessageId receipt) -> "queued > 0 AND queued = 2 AND id = @receipt", [ "@receipt", box receipt ]
                | None -> "queued > 0 AND queued = 1", []

            let queued =
                query
                    transaction
                    $"SELECT %s{storedMessageColumns} FROM messages WHERE session_id = @session AND %s{filter} ORDER BY seq;"
                    (("@session", box id) :: parameters)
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
                              """UPDATE messages SET queued = 0, parent_id = @parent,
                                     first_user_id = coalesce((SELECT first_user_id FROM messages WHERE id = @parent), first_user_id),
                                     last_background_id = coalesce(last_background_id,
                                         (SELECT last_background_id FROM messages WHERE id = @parent))
                                 WHERE id = @id;"""
                              [ "@parent", optional (head |> Option.map (fun (MessageId p) -> p))
                                "@id", box message ]
                          |> ignore

                          let parent = head
                          head <- Some stored.message.id

                          yield
                              { stored with
                                  queued = false
                                  message = { stored.message with parent = parent } } ]

                let last = List.last attached

                let dirty =
                    attached |> List.exists (fun stored -> needsRecovery stored.message.body)

                setHead transaction session last.message dirty
                attached)

    member internal _.HasQueued(SessionId id, ?requiringStep: bool) =
        read (fun transaction ->
            query
                transaction
                """SELECT 1 FROM messages WHERE session_id = @session AND queued > 0 AND queued = 1
                   AND (@requiringStep = 0 OR kind <> 'harness') LIMIT 1;"""
                [ "@session", box id; "@requiringStep", box (defaultArg requiringStep false) ]
                ignore
            |> List.isEmpty
            |> not)

    member internal _.HasObservedMessages(SessionId id) =
        read (fun transaction ->
            query transaction """SELECT EXISTS(
                    SELECT 1 FROM messages WHERE session_id = @session AND kind NOT IN ('summary', 'notice')
                );""" [ "@session", box id ] (fun reader -> reader.GetBoolean 0)
            |> List.exactlyOne)

    /// Every attached message of a Session, keyed by ID, for path walks.
    member internal _.Messages(session) =
        read (fun transaction -> messagesIn transaction session)

    member _.SearchMessages<'Hit>
        (filter: MessageSearchFilter, tryMatch: Message -> 'Hit option, limit: int)
        : (Session * Message * 'Hit) list * bool =
        if limit <= 0 then
            [], false
        else
            read (fun transaction ->
                let sessionConditions =
                    [ if not filter.includeClosed then
                          "closed = 0"
                      if filter.rootsOnly then
                          "parent_id IS NULL"
                      // Rewinding or attaching older queued input can leave a newer message off the head.
                      if filter.since.IsSome then
                          "(last_activity_at >= @since OR EXISTS (SELECT 1 FROM messages WHERE session_id = sessions.id AND queued = 0 AND created_at >= @since))" ]

                let where =
                    if sessionConditions.IsEmpty then
                        ""
                    else
                        " WHERE " + String.concat " AND " sessionConditions

                let since =
                    [ for at in Option.toList filter.since -> "@since", box (lowerMillis at) ]

                let sessions =
                    query transaction ($"SELECT %s{sessionColumns} FROM sessions" + where) since readSession
                    |> List.filter filter.sessionFilter

                if sessions.IsEmpty then
                    [], false
                else
                    let byId = sessions |> List.map (fun session -> session.id, session) |> Map.ofList

                    let ids =
                        sessions |> List.map (fun session -> let (SessionId id) = session.id in id)

                    let searchParameter, sql = MessageSearch.sql filter
                    use command = new SqliteCommand(sql, transaction.Connection, transaction)
                    parameter command "@sessions" (box (Json.write ids))

                    for name, value in Option.toList searchParameter do
                        parameter command name (box value)

                    for name, value in since do
                        parameter command name value

                    for at in Option.toList filter.until do
                        parameter command "@until" (box (toUnix at))

                    for kinds in Option.toList filter.kinds do
                        parameter command "@kinds" (box (Json.write (List.map MessageKind.name kinds)))

                    use reader = command.ExecuteReader()
                    let hits = ResizeArray<Session * Message * 'Hit>()

                    while hits.Count <= limit && reader.Read() do
                        let message = readMessage reader

                        match tryMatch message with
                        | Some hit -> hits.Add(byId[message.session], message, hit)
                        | None -> ()

                    hits |> Seq.truncate limit |> List.ofSeq, hits.Count > limit)

    /// Reads at most limit original attached rows, newest first, including ancestors behind a Summary.
    member internal _.RecentBranch(SessionId session, MessageId head, limit: int) =
        read (fun transaction ->
            query
                transaction
                """WITH RECURSIVE recent(id, parent_id, depth) AS (
                       SELECT id, parent_id, 0 FROM messages WHERE id = @head AND session_id = @session AND queued = 0
                       UNION ALL
                       SELECT m.id, m.parent_id, r.depth + 1 FROM recent r JOIN messages m ON m.id = r.parent_id
                       WHERE r.depth + 1 < @limit AND m.session_id = @session AND m.queued = 0
                   )
                   SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body
                   FROM recent r JOIN messages m ON m.id = r.id ORDER BY r.depth;"""
                [ "@head", box head; "@session", box session; "@limit", box limit ]
                readMessage)

    member internal _.ActiveBranch(id: SessionId) =
        read (fun transaction -> activeBranchIn transaction id)

    member internal _.ReadHistory(id, activeBranchOnly, anchor) =
        read (fun transaction ->
            sessionIn transaction id
            |> Option.map (fun _ ->
                if activeBranchOnly then
                    activeBranchIn transaction id
                else
                    match anchor with
                    | Some(message, radius) -> attachedIn transaction id (Some message) radius
                    | None -> attachedIn transaction id None 0))

    /// Whether an attached message is on the Session's active head-to-root path.
    member _.IsOnBranch(SessionId session, MessageId message) : bool =
        read (fun transaction ->
            query
                transaction
                (branch + " SELECT 1 FROM branch WHERE id = @message LIMIT 1;")
                (("@message", box message) :: branchParameters (SessionId session) None true true)
                ignore
            |> List.isEmpty
            |> not)

    /// Reads one visible record and, when requested, the results of its specific call.
    member _.ReadRecord(SessionId sid as session, MessageId id, ?callId: string) =
        read (fun transaction ->
            let parameters = ("@message", box id) :: branchParameters session None true true

            query
                transaction
                (branch
                 + $" SELECT %s{storedMessageColumns} FROM messages WHERE id = @message AND session_id = @session
                      AND (queued = 1 OR EXISTS (SELECT 1 FROM branch WHERE id = @message));")
                parameters
                readStoredMessage
            |> List.tryHead
            |> Option.map (fun stored ->
                let outcome =
                    match callId, stored.message.body with
                    | Some call, MessageBody.Assistant _ ->
                        query
                            transaction
                            (branch
                             + """ SELECT m.body FROM branch b JOIN messages m ON m.id = b.id
                                   WHERE b.depth < (SELECT depth FROM branch WHERE id = @message)
                                     AND b.kind = 'result' AND json_extract(m.body, @resultCall) = @call
                                   ORDER BY b.depth DESC;""")
                            ([ "@call", box call; "@resultCall", box StorePath.resultCallId ] @ parameters)
                            (fun reader -> Json.read<MessageBody> (reader.GetString 0))
                        |> List.tryPick (function
                            | MessageBody.Result(_, TaskReply.Finished outcome) -> Some outcome
                            | MessageBody.Result(_, TaskReply.Started(TaskId task, _)) ->
                                query
                                    transaction
                                    "SELECT state FROM tasks WHERE id = @task AND session_id = @session AND done = 1;"
                                    [ "@task", box task; "@session", box sid ]
                                    (fun reader -> Json.read<TaskState> (reader.GetString 0))
                                |> List.tryPick (function
                                    | TaskState.Done outcome -> Some outcome
                                    | _ -> None)
                            | _ -> None)
                    | _ -> None

                stored, outcome))

    /// The latest arrival sequence, or zero before the first message.
    member _.LatestSequence(id) =
        read (fun transaction -> latestSequenceIn transaction id)

    /// Unfinished tasks and the current arrival sequence from one snapshot.
    member _.ObserveUnfinishedTasks(id) =
        read (fun transaction -> unfinishedTasksIn transaction id, latestSequenceIn transaction id)

    /// Every message of a Session with its sequence, attached or queued, in arrival order.
    member _.Log(id) =
        read (fun transaction -> logIn transaction id)

    /// The Session, its message log, and its tasks from one committed snapshot.
    member _.Observe(id: SessionId) : (Session * StoredMessage list * TaskRecord list) option =
        read (fun transaction ->
            sessionIn transaction id
            |> Option.map (fun session -> session, logIn transaction id, tasksIn transaction id))

    member internal _.ObserveInspection(SessionId id as session) =
        read (fun transaction ->
            sessionIn transaction session
            |> Option.map (fun current ->
                let counts =
                    query transaction """SELECT count(*), count(CASE WHEN kind = 'summary' THEN 1 END)
                           FROM messages WHERE session_id = @id;""" [ "@id", box id ] (fun reader ->
                        reader.GetInt64 0, reader.GetInt64 1)
                    |> List.exactlyOne

                current, counts, pathIn transaction session current.head false false, tasksIn transaction session))

    member internal _.RewindInputs(SessionId id as session, head) =
        read (fun transaction ->
            if not (validHead transaction session head) then
                Error invalidHead
            else
                let kept =
                    query
                        transaction
                        (branch + " SELECT id FROM branch;")
                        (branchParameters session head true false)
                        (fun reader -> MessageId(reader.GetString 0))

                let detached =
                    query
                        transaction
                        "SELECT id FROM messages WHERE session_id = @id AND queued > 0 AND queued = 1 ORDER BY seq;"
                        [ "@id", box id ]
                        (fun reader -> MessageId(reader.GetString 0))

                Ok(kept, detached))

    /// Metadata and current context for one Session from the same committed snapshot.
    member _.ObserveActive(SessionId id) =
        read (fun transaction ->
            query
                transaction
                $"SELECT %s{sessionColumns}, last_activity_at, %s{previewColumn} FROM sessions WHERE id = @id;"
                [ "@id", box id; "@parts", box inputPartsPath ]
                readSummaryRow
            |> List.tryHead
            |> Option.map (fun ((session, _, _) as row) ->
                metadata (unfinishedTasksIn transaction session.id) row,
                pathIn transaction session.id session.head false false
                @ queuedIn transaction session.id))

    member _.ObserveSummaries(?includeClosed: bool, ?rootsOnly: bool, ?since: DateTimeOffset, ?until: DateTimeOffset) =
        read (fun transaction ->
            let rows =
                activityRowsIn transaction (defaultArg includeClosed true) (defaultArg rootsOnly false) since until

            let tasks = unfinishedTasksBySession transaction rows

            rows
            |> List.map (fun ((session, _, _) as row) ->
                metadata (tasks.TryFind session.id |> Option.defaultValue []) row))

    member _.HasUnfinishedTasks() : bool =
        read (fun transaction ->
            query
                transaction
                """SELECT 1 FROM tasks t CROSS JOIN sessions s ON s.id = t.session_id
                   WHERE s.closed = 0 AND t.done = 0
                   LIMIT 1;"""
                []
                ignore
            |> List.isEmpty
            |> not)

    member internal _.UnfinishedTasks(session) =
        read (fun transaction -> unfinishedTasksIn transaction session)

    member internal _.Head(SessionId id) =
        read (fun transaction ->
            query
                transaction
                """SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body
                   FROM sessions s JOIN messages m ON m.id = s.head_id
                   WHERE s.id = @id AND m.session_id = s.id AND m.queued = 0;"""
                [ "@id", box id ]
                readMessage
            |> List.tryHead)

    member internal _.PreviewInputs(SessionId id as session) =
        read (fun transaction ->
            sessionIn transaction session
            |> Option.map (fun current ->
                let queued =
                    query
                        transaction
                        $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued > 0 ORDER BY seq;"
                        [ "@session", box id ]
                        readMessage

                current, queued))

    member internal _.PreviewHistory(current: Session) =
        // Archive scans should not make a caller holding the host gate wait for the store's shared reader.
        use reader = connect directory SqliteOpenMode.ReadOnly
        reader.Open()
        use transaction = reader.BeginTransaction(deferred = true)

        let path = pathIn transaction current.id current.head false false

        let audit =
            query
                transaction
                (branch
                 + """ SELECT b.kind, b.id,
                            CASE WHEN b.kind = 'assistant' THEN json_extract(m.body, @assistantModel) END,
                            CASE WHEN b.kind = 'assistant' THEN json_extract(m.body, @assistantUsage) END
                       FROM branch b CROSS JOIN messages m ON m.id = b.id
                       WHERE b.kind IN ('summary', 'assistant') ORDER BY b.depth DESC;""")
                ([ "@assistantModel", box StorePath.assistantModel
                   "@assistantUsage", box StorePath.assistantUsage ]
                 @ branchParameters current.id current.head true false)
                (fun row ->
                    if row.GetString 0 = "summary" then
                        CacheAuditEntry.Summary
                    else
                        CacheAuditEntry.Assistant(
                            MessageId(row.GetString 1),
                            row.GetString 2,
                            Json.read<Usage> (row.GetString 3)
                        ))

        transaction.Commit()
        path, audit

    member internal _.ActivePath(session) =
        read (fun transaction ->
            sessionIn transaction session
            |> Option.map (fun current -> current, pathIn transaction session current.head false false))

    /// The active path of a Session from its latest Summary to its head.
    member this.Path(session) =
        this.ActivePath(session) |> Option.map snd |> Option.defaultValue []

    member internal _.CreateTask(session, call, state, turn: MessageId) =
        write (fun transaction -> createTask transaction session turn call state)

    /// Moves a task to a new state, stamping start and finish times. Returns the previous state.
    member internal _.SetTaskState(id, state, now) =
        write (fun transaction ->
            let previous = taskStateIn transaction id

            match previous with
            | Some(TaskState.Done _)
            | None -> ()
            | Some _ -> setTaskState transaction id state now

            previous)

    member internal _.ApplyRecovery(session, plan, now) =
        write (fun transaction ->
            applyRecovery transaction (sessionIn transaction session |> Option.get) plan now
            |> ignore)

    member internal _.Recover(session, plan, now) =
        write (fun transaction ->
            let current = sessionIn transaction session |> Option.get
            let recovery = recoveryPlan transaction current plan

            let messages = applyRecovery transaction current recovery now
            markClean transaction session
            List.map fst recovery.settle, messages)

    member internal _.TryMarkClean(SessionId id as session, plan) =
        write (fun transaction ->
            let dirty =
                query
                    transaction
                    "SELECT 1 FROM sessions WHERE id = @id AND needs_recovery = 1;"
                    [ "@id", box id ]
                    ignore
                |> List.isEmpty
                |> not

            if dirty && not (hasUnfinishedIn transaction session) then
                if
                    activeRecoveryMessages transaction session |> plan [] |> isEmpty
                    && not (hasUnreportedBackgroundTask transaction session)
                then
                    markClean transaction session)

    member _.Task(TaskId id) =
        read (fun transaction ->
            query transaction $"SELECT %s{taskColumns} FROM tasks WHERE id = @id;" [ "@id", box id ] readTask
            |> List.tryHead)

    member _.Tasks(session) =
        read (fun transaction -> tasksIn transaction session)

    member internal _.DeleteRows(SessionId id) =
        lock writeGate (fun () ->
            let deleted =
                write (fun transaction ->
                    let removed =
                        query transaction """WITH RECURSIVE tree(id, depth) AS (
                                   SELECT id, 0 FROM sessions WHERE id = @id
                                   UNION ALL SELECT s.id, t.depth + 1 FROM sessions s JOIN tree t ON s.parent_id = t.id)
                               SELECT id FROM tree ORDER BY depth DESC;""" [ "@id", box id ] (fun reader ->
                            reader.GetString 0)

                    let json = Json.write removed

                    execute
                        transaction
                        """DELETE FROM messages_fts WHERE rowid IN
                           (SELECT seq FROM messages WHERE session_id IN (SELECT value FROM json_each(@ids)));"""
                        [ "@ids", box json ]
                    |> ignore

                    for table in [ "tasks"; "messages" ] do
                        execute
                            transaction
                            $"DELETE FROM %s{table} WHERE session_id IN (SELECT value FROM json_each(@ids));"
                            [ "@ids", box json ]
                        |> ignore

                    for child in removed do
                        execute transaction "DELETE FROM sessions WHERE id = @id;" [ "@id", box child ]
                        |> ignore

                    List.rev removed |> List.map SessionId)

            for id in deleted do
                deleting.Add id |> ignore

            deleted)

    member internal this.DeleteDirectories(ids) =
        try
            for id in ids do
                let path = this.SessionDirectory id

                try
                    Directory.Delete(path, true)
                with :? DirectoryNotFoundException when not (Directory.Exists path) ->
                    ()
        finally
            lock writeGate (fun () ->
                for id in ids do
                    deleting.Remove id |> ignore)

    /// Deletes a Session, its descendants, and their files.
    member internal this.Delete(id) =
        let deleted = this.DeleteRows id
        this.DeleteDirectories deleted
        deleted

    interface IDisposable with
        member _.Dispose() =
            try
                lock readGate readConnection.Dispose
            finally
                try
                    lock writeGate writeConnection.Dispose
                finally
                    shared.Dispose()
