namespace Galatea.Agent

open System
open System.IO
open System.Text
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
      results: (string * TaskReply) list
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

type SessionSummaryRecord =
    { session: Session
      firstUserParts: Part list option
      lastActivityAt: DateTimeOffset
      unfinishedTasks: TaskRecord list }

type MessageSearchFilter =
    { sessionFilter: Session -> bool
      includeClosed: bool
      rootsOnly: bool
      kinds: string list option
      errorsOnly: bool
      since: DateTimeOffset option
      until: DateTimeOffset option
      query: string }

module internal MessageClassification =
    let kind =
        function
        | MessageBody.Input(Source.User, _) -> "user"
        | MessageBody.Input(Source.Agent _, _) -> "agent"
        | MessageBody.Input(Source.Task _, _) -> "task"
        | MessageBody.Assistant _ -> "assistant"
        | MessageBody.Summary _ -> "summary"
        | MessageBody.Input(Source.Harness _, _) -> "harness"
        | MessageBody.Result _ -> "result"
        | MessageBody.Notice _ -> "notice"

    let hasError =
        function
        | MessageBody.Result(_, TaskReply.Finished(Outcome.Failed _ | Outcome.Denied _ | Outcome.Unknown _)) -> true
        | _ -> false

module internal MessageSearch =
    let private quote (text: string) =
        "\"" + text.Replace("\"", "\"\"") + "\""

    // FTS5 folds an older Unicode repertoire. Include every ordinal casing of a seed
    // trigram when a literal contains non-ASCII cased text; tryMatch checks the full body.
    let private casings =
        lazy
            ([ for code in 0..0x10FFFF do
                   if Rune.IsValid code then
                       let rune = Rune code
                       let upper = Rune.ToUpperInvariant rune

                       if rune <> upper then
                           yield upper, rune ]
             |> List.groupBy fst
             |> List.map (fun (upper, forms) -> upper, upper :: List.map snd forms)
             |> Map.ofList)

    let private phrase (query: string) =
        let seed = query.EnumerateRunes() |> Seq.truncate 3 |> Seq.toList

        if seed.Length < 3 || query.Contains '\000' then
            None
        elif
            query.EnumerateRunes()
            |> Seq.exists (fun r -> not r.IsAscii && (Rune.ToUpperInvariant r <> r || Rune.ToLowerInvariant r <> r))
        then
            let forms rune =
                casings.Value
                |> Map.tryFind (Rune.ToUpperInvariant rune)
                |> Option.defaultValue [ rune ]

            let alternatives =
                seed
                |> List.fold
                    (fun prefixes rune ->
                        [ for prefix: string in prefixes do
                              for form in forms rune -> prefix + form.ToString() ])
                    [ "" ]

            query :: alternatives
            |> List.distinct
            |> List.map quote
            |> String.concat " OR "
            |> Some
        else
            Some(quote query)

    let sql (filter: MessageSearchFilter) =
        let candidate = phrase filter.query

        let conditions =
            [ "m.queued = 0"
              "m.session_id IN (SELECT value FROM json_each(@sessions))"
              if candidate.IsSome then
                  "messages_fts MATCH @ftsQuery"
              if filter.kinds.IsSome then
                  "m.kind IN (SELECT value FROM json_each(@kinds))"
              if filter.errorsOnly then
                  "m.has_error = 1"
              if filter.since.IsSome then
                  "m.created_at >= @since"
              if filter.until.IsSome then
                  "m.created_at <= @until" ]
            |> String.concat " AND "

        let source, sequence =
            if candidate.IsSome then
                "messages_fts CROSS JOIN messages m ON m.seq = messages_fts.rowid", "messages_fts.rowid"
            else
                "messages m NOT INDEXED", "m.seq"

        candidate,
        $"SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body FROM %s{source} WHERE %s{conditions} ORDER BY %s{sequence} DESC;"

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
/// It holds no policy. Each store owns a reader and a writer over the same WAL database.
type Store
    private (directory: string, writeConnection: SqliteConnection, readConnection: SqliteConnection, shared: FileStream)
    =
    let writeGate = obj ()
    let readGate = obj ()

    static let schemaVersion = 6L

    static let workspaceWriteColumn =
        "workspace_write INTEGER NOT NULL DEFAULT 0 CHECK (workspace_write IN (0, 1) AND (workspace_write = 0 OR parent_id IS NOT NULL))"

    static let schema =
        $"""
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
            %s{workspaceWriteColumn}
        ) STRICT;
        CREATE INDEX sessions_root ON sessions(root_id);
        CREATE INDEX sessions_parent ON sessions(parent_id) WHERE parent_id IS NOT NULL;
        CREATE INDEX sessions_recovery ON sessions(id) WHERE needs_recovery = 1;
        CREATE INDEX sessions_activity ON sessions(closed, last_activity_at DESC);
        CREATE INDEX sessions_roots_activity ON sessions(closed, last_activity_at DESC) WHERE parent_id IS NULL;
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
            UNIQUE (session_id, client_id)
        ) STRICT;
        CREATE INDEX messages_session ON messages(session_id, seq);
        CREATE INDEX messages_session_queued ON messages(session_id, seq) WHERE queued = 1;
        CREATE INDEX messages_kind_seq ON messages(kind, seq DESC) WHERE queued = 0;
        CREATE INDEX messages_created_at ON messages(created_at DESC) WHERE queued = 0;
        CREATE INDEX messages_errors ON messages(session_id, seq DESC) WHERE queued = 0 AND has_error = 1;
        CREATE INDEX messages_session_time ON messages(session_id, created_at) WHERE queued = 0;
        CREATE VIRTUAL TABLE messages_fts USING fts5(body_text, tokenize='trigram');
        CREATE TABLE tasks (
            id TEXT PRIMARY KEY NOT NULL,
            session_id TEXT NOT NULL REFERENCES sessions(id),
            turn_id TEXT REFERENCES messages(id),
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
        { id = SessionId(reader.GetString 0)
          parent = text reader 1 |> Option.map SessionId
          root = SessionId(reader.GetString 2)
          title = text reader 3
          head = text reader 4 |> Option.map MessageId
          settings = Json.read<Settings> (reader.GetString 5)
          spent = Json.read<Usage> (reader.GetString 6)
          budget = integer reader 7
          closed = reader.GetInt64 8 <> 0L
          createdAt = ofUnix (reader.GetInt64 9)
          selector = text reader 10
          workspaceWrite = reader.GetInt64 11 = 1L }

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

    let sessionsIn transaction =
        query transaction $"SELECT %s{sessionColumns} FROM sessions ORDER BY created_at;" [] readSession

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

        let sequence =
            query
                transaction
                "INSERT INTO messages(id, session_id, parent_id, client_id, client_digest, origin_id, queued, kind, has_error, body, created_at) VALUES (@id, @session, @parent, @client, @digest, @origin, @queued, @kind, @error, @body, @at) RETURNING seq;"
                [ "@id", box id
                  "@session", box session
                  "@parent", optional (parent |> Option.map (fun (MessageId p) -> p))
                  "@client", optional (client |> Option.map _.id)
                  "@digest", optional (client |> Option.map _.digest)
                  "@origin", optional (origin |> Option.map (fun (MessageId id) -> id))
                  "@queued", box (if queued then 1L else 0L)
                  "@kind", box (MessageClassification.kind body)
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
          queued = queued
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
                   needs_recovery = max(needs_recovery, @dirty) WHERE id = @id;"""
            [ "@head", box head
              "@at", box (toUnix message.at)
              "@dirty", box (if dirty then 1L else 0L)
              "@id", box session ]
        |> ignore

    let queueMessage transaction (SessionId id as session) client origin body now =
        let stored = insertMessage transaction session None true client origin body now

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

    let moveHead transaction (SessionId id) head detached =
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
                  let message = insertMessage transaction session head false None origin body now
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
            WHERE id = @head AND session_id = @session AND queued = 0
            UNION ALL
            SELECT m.id, m.parent_id, b.depth + 1, m.kind, m.seq
            FROM branch b JOIN messages m ON m.id = b.parent_id
            WHERE (@through_summary = 1 OR b.kind <> 'summary') AND m.session_id = @session AND m.queued = 0
        )"""

    let branchParameters (SessionId id) head throughSummary =
        [ "@session", box id
          "@head", optional (head |> Option.map (fun (MessageId message) -> message))
          "@through_summary", box (if throughSummary then 1L else 0L) ]

    let pathIn transaction session head throughSummary =
        query
            transaction
            (branch
             + """ SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body
                   FROM branch b CROSS JOIN messages m ON m.id = b.id ORDER BY b.depth DESC;""")
            (branchParameters session head throughSummary)
            readMessage

    let activeBranch =
        """WITH RECURSIVE branch(id, parent_id, depth) AS (
            SELECT m.id, m.parent_id, 0 FROM sessions s JOIN messages m ON m.id = s.head_id
            WHERE s.id = @session AND m.session_id = @session AND m.queued = 0
            UNION ALL
            SELECT m.id, m.parent_id, b.depth + 1 FROM branch b JOIN messages m ON m.id = b.parent_id
            WHERE m.session_id = @session AND m.queued = 0
        )"""

    let activeBranchIn transaction (SessionId id) =
        query
            transaction
            (activeBranch
             + """ SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body
                FROM branch b CROSS JOIN messages m ON m.id = b.id ORDER BY b.depth DESC;""")
            [ "@session", box id ]
            readMessage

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
            $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued = 1 ORDER BY seq;"
            [ "@session", box id ]
            readMessage

    let inputPartsPath = "$." + nameof MessageBody.Input + "[1]"

    let firstUserPartsIn transaction (session: Session) =
        query
            transaction
            (branch
             + """
                SELECT json_extract(body, @parts) FROM messages WHERE id = coalesce(
                    (SELECT id FROM branch WHERE kind = 'user' ORDER BY depth DESC LIMIT 1),
                    (SELECT id FROM messages WHERE session_id = @session AND queued = 1 AND kind = 'user'
                     ORDER BY seq LIMIT 1));""")
            (("@parts", box inputPartsPath) :: branchParameters session.id session.head true)
            (fun reader -> Json.read<Part list> (reader.GetString 0))
        |> List.tryHead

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
            [ for at in Option.toList since -> "@since", box (lowerMillis at)
              for at in Option.toList until -> "@until", box (toUnix at) ]

        let openSessions =
            $"SELECT %s{sessionColumns}, last_activity_at FROM sessions WHERE closed = 0%s{constraints}"

        let sessions =
            if includeClosed then
                openSessions
                + $" UNION ALL SELECT %s{sessionColumns}, last_activity_at FROM sessions WHERE closed = 1%s{constraints}"
            else
                openSessions

        query transaction (sessions + " ORDER BY last_activity_at DESC;") parameters (fun reader ->
            readSession reader, ofUnix (reader.GetInt64 12))

    let metadataIn transaction (session, lastActivityAt) : SessionSummaryRecord =
        { session = session
          firstUserParts = firstUserPartsIn transaction session
          lastActivityAt = lastActivityAt
          unfinishedTasks = unfinishedTasksIn transaction session.id }

    let recoveryPlan transaction (current: Session) plan =
        let (SessionId id) = current.id

        let queuedReports =
            query
                transaction
                $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued = 1 AND kind = 'task' ORDER BY seq;"
                [ "@session", box id ]
                readMessage

        let path = pathIn transaction current.id current.head true @ queuedReports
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

        if not messages.IsEmpty then
            appendAfter transaction current.id current.head messages |> ignore

    let createSession transaction settings parent title now chosenId selector workspaceWrite =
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
                "INSERT INTO sessions(id, parent_id, root_id, title, selector, settings, spent, created_at, last_activity_at, workspace_write) VALUES (@id, @parent, @root, @title, @selector, @settings, @spent, @at, @at, @workspaceWrite);"
                [ "@id", box id
                  "@parent", optional (parent |> Option.map (fun (SessionId p) -> p))
                  "@root", box (root |> Option.map (fun (SessionId r) -> r) |> Option.defaultValue id)
                  "@title", optional title
                  "@selector", optional selector
                  "@settings", box (Json.write settings)
                  "@spent", box (Json.write Usage.zero)
                  "@workspaceWrite", box (if workspaceWrite then 1L else 0L)
                  "@at", box (toUnix now) ]
            |> ignore

            sessionIn transaction (SessionId id) |> Option.get)

    let queueFromAgent transaction child origin parent prompt now =
        let body = MessageBody.Input(Source.Agent parent, [ Part.Text prompt ])
        queueMessage transaction child None (Some origin) body now

    let createTask transaction session turn (call: ToolCall) state =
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
              "@turn", optional (turn |> Option.map (fun (MessageId id) -> id))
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

        let connect mode =
            new SqliteConnection(
                SqliteConnectionStringBuilder(
                    DataSource = Path.Combine(directory, "agent.sqlite"),
                    Mode = mode,
                    Pooling = false,
                    DefaultTimeout = 10
                )
                    .ToString()
            )

        let writeConnection = connect SqliteOpenMode.ReadWriteCreate

        try
            writeConnection.Open()

            let checkVersion found =
                if found <> 0L && found <> 5L && found <> schemaVersion then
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

                if found <> schemaVersion then
                    use create = writeConnection.CreateCommand()
                    create.Transaction <- transaction

                    let update =
                        if found = 0L then
                            schema
                        else
                            $"ALTER TABLE sessions ADD COLUMN %s{workspaceWriteColumn};"

                    create.CommandText <- update + $"PRAGMA user_version = %d{schemaVersion};"
                    create.ExecuteNonQuery() |> ignore

                transaction.Commit()

            let readConnection = connect SqliteOpenMode.ReadOnly

            try
                readConnection.Open()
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
            ?selector: string
        ) =
        write (fun transaction -> createSession transaction settings parent title now id selector false)

    member internal _.CreateAgentSession(settings, parent, origin, prompt, now, workspaceWrite) =
        write (fun transaction ->
            createSession transaction settings (Some parent) None now None None workspaceWrite
            |> Result.map (fun child ->
                queueFromAgent transaction child.id origin parent prompt now |> ignore
                child))

    member _.Session(id) =
        read (fun transaction -> sessionIn transaction id)

    member _.Sessions() = read sessionsIn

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
    member _.MoveHead(session, head: MessageId option, ?detachQueued: MessageId list) =
        write (fun transaction -> moveHead transaction session head (defaultArg detachQueued []))

    /// Appends a message after the current head and moves the head to it.
    member _.Append(session, body: MessageBody, now: DateTimeOffset) =
        write (fun transaction ->
            let current =
                sessionIn transaction session
                |> Option.defaultWith (fun () -> invalidArg (nameof session) "The Session does not exist.")

            appendAfter transaction session current.head [ body, None, now ]
            |> List.exactlyOne)

    member internal _.AppendTurnResults(session, replies, now) =
        write (fun transaction ->
            let current = sessionIn transaction session |> Option.get

            appendAfter
                transaction
                session
                current.head
                (replies
                 |> List.map (fun (call, reply) -> MessageBody.Result(call, reply), None, now)))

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
            | None -> Ok(queueMessage transaction session None None body now)
            | Some request ->
                match byClientId transaction session request.id with
                | Some(existing, digest) when digest = Some request.digest -> Ok existing
                | Some _ -> Error "This request ID was already used for different content."
                | None -> Ok(queueMessage transaction session client None body now))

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

                let last = List.last attached

                let dirty =
                    attached |> List.exists (fun stored -> needsRecovery stored.message.body)

                setHead transaction session last.message dirty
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

    member _.HasObservedMessages(SessionId id) =
        read (fun transaction ->
            query transaction """SELECT EXISTS(
                    SELECT 1 FROM messages WHERE session_id = @session AND kind NOT IN ('summary', 'notice')
                );""" [ "@session", box id ] (fun reader -> reader.GetBoolean 0)
            |> List.exactlyOne)

    /// Every attached message of a Session, keyed by ID, for path walks.
    member _.Messages(session) =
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

                    let candidate, sql = MessageSearch.sql filter
                    use command = new SqliteCommand(sql, transaction.Connection, transaction)
                    parameter command "@sessions" (box (Json.write ids))

                    for phrase in Option.toList candidate do
                        parameter command "@ftsQuery" (box phrase)

                    for name, value in since do
                        parameter command name value

                    for at in Option.toList filter.until do
                        parameter command "@until" (box (toUnix at))

                    for kinds in Option.toList filter.kinds do
                        parameter command "@kinds" (box (Json.write kinds))

                    use reader = command.ExecuteReader()
                    let hits = ResizeArray<Session * Message * 'Hit>()

                    while hits.Count <= limit && reader.Read() do
                        let message = readMessage reader

                        match tryMatch message with
                        | Some hit -> hits.Add(byId[message.session], message, hit)
                        | None -> ()

                    hits |> Seq.truncate limit |> List.ofSeq, hits.Count > limit)

    member _.ActiveBranch(id: SessionId) =
        read (fun transaction -> activeBranchIn transaction id)

    member internal _.ReadHistory(id, activeBranchOnly, anchor, around) =
        read (fun transaction ->
            sessionIn transaction id
            |> Option.map (fun _ ->
                if activeBranchOnly then
                    activeBranchIn transaction id
                else
                    attachedIn transaction id anchor around))

    /// Whether an attached message is on the Session's active head-to-root path.
    member _.IsOnBranch(SessionId session, MessageId message) : bool =
        read (fun transaction ->
            query
                transaction
                (activeBranch + " SELECT 1 FROM branch WHERE id = @message LIMIT 1;")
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

    member internal _.ObserveInspection(SessionId id as session) =
        read (fun transaction ->
            sessionIn transaction session
            |> Option.map (fun current ->
                let counts =
                    query transaction """SELECT count(*), count(CASE WHEN kind = 'summary' THEN 1 END)
                           FROM messages WHERE session_id = @id;""" [ "@id", box id ] (fun reader ->
                        reader.GetInt64 0, reader.GetInt64 1)
                    |> List.exactlyOne

                current, counts, pathIn transaction session current.head false, tasksIn transaction session))

    member internal _.RewindInputs(SessionId id as session, head) =
        read (fun transaction ->
            let kept =
                query
                    transaction
                    (branch + " SELECT id, seq FROM branch;")
                    (branchParameters session head true)
                    (fun reader -> MessageId(reader.GetString 0), reader.GetInt64 1)

            let detached =
                query
                    transaction
                    "SELECT id FROM messages WHERE session_id = @id AND queued = 1 ORDER BY seq;"
                    [ "@id", box id ]
                    (fun reader -> MessageId(reader.GetString 0))

            kept, detached)

    /// Metadata and current context for one Session from the same committed snapshot.
    member _.ObserveActive(SessionId id) =
        read (fun transaction ->
            query
                transaction
                $"SELECT %s{sessionColumns}, last_activity_at FROM sessions WHERE id = @id;"
                [ "@id", box id ]
                (fun reader -> readSession reader, ofUnix (reader.GetInt64 12))
            |> List.tryHead
            |> Option.map (fun ((session, _) as row) ->
                metadataIn transaction row,
                pathIn transaction session.id session.head false
                @ queuedIn transaction session.id))

    member _.ObserveSummaries(?includeClosed: bool, ?rootsOnly: bool, ?since: DateTimeOffset, ?until: DateTimeOffset) =
        read (fun transaction ->
            activityRowsIn transaction (defaultArg includeClosed true) (defaultArg rootsOnly false) since until
            |> List.map (metadataIn transaction))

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

    /// The active path of a Session from its latest Summary to its head.
    member _.Path(session) =
        read (fun transaction ->
            match sessionIn transaction session with
            | Some current -> pathIn transaction session current.head false
            | None -> [])

    member _.CreateTask(session, call, state, ?turn: MessageId) =
        write (fun transaction -> createTask transaction session turn call state)

    /// Moves a task to a new state, stamping start and finish times. Returns the previous state.
    member _.SetTaskState(id, state, now) =
        write (fun transaction ->
            let previous = taskStateIn transaction id

            match previous with
            | Some(TaskState.Done _)
            | None -> ()
            | Some _ -> setTaskState transaction id state now

            previous)

    member internal _.ApplyRecovery(session, plan, now) =
        write (fun transaction -> applyRecovery transaction (sessionIn transaction session |> Option.get) plan now)

    member internal _.Recover(session, plan, now) =
        write (fun transaction ->
            let current = sessionIn transaction session |> Option.get
            let recovery = recoveryPlan transaction current plan

            if not (isEmpty recovery) then
                applyRecovery transaction current recovery now

            markClean transaction session)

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
                let current = sessionIn transaction session |> Option.get

                if recoveryPlan transaction current plan |> isEmpty then
                    markClean transaction session)

    member _.Task(TaskId id) =
        read (fun transaction ->
            query transaction $"SELECT %s{taskColumns} FROM tasks WHERE id = @id;" [ "@id", box id ] readTask
            |> List.tryHead)

    member _.Tasks(session) =
        read (fun transaction -> tasksIn transaction session)

    /// Deletes a Session, its descendants, and their files. Nothing is deleted automatically.
    member this.Delete(SessionId id) =
        write (fun transaction ->
            let removed =
                query transaction """WITH RECURSIVE tree(id) AS (
                           SELECT id FROM sessions WHERE id = @id
                           UNION ALL SELECT s.id FROM sessions s JOIN tree t ON s.parent_id = t.id)
                       SELECT id FROM tree;""" [ "@id", box id ] (fun reader -> reader.GetString 0)

            for child in removed do
                let path = this.SessionDirectory(SessionId child)

                try
                    Directory.Delete(path, true)
                with :? DirectoryNotFoundException when not (Directory.Exists path) ->
                    ()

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

            // Children first, so parent references never dangle.
            for child in List.rev removed do
                execute transaction "DELETE FROM sessions WHERE id = @id;" [ "@id", box child ]
                |> ignore

            List.map SessionId removed)

    interface IDisposable with
        member _.Dispose() =
            try
                lock readGate readConnection.Dispose
            finally
                try
                    lock writeGate writeConnection.Dispose
                finally
                    shared.Dispose()
