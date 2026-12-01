namespace Galatea.Agent

open System
open System.IO
open System.Threading
open System.Collections.Generic
open Microsoft.Data.Sqlite
open StoreSchema
open StoreSql
open StoreSessions
open StoreMessages
open StoreTasks
open StoreRecovery

type internal AttachedObservation =
    { head: MessageId option
      firstUserId: MessageId option
      todos: TodoItem list option }

type internal SessionObservationMetadata =
    { session: Session
      depth: int
      lastActivityAt: DateTimeOffset
      unfinishedTasks: TaskRecord list
      todos: TodoItem list option
      indexedPreview: MessageId option
      queuedPreview: MessageId option
      queuedIds: MessageId list }

type internal SessionObservationMessages =
    { attachedPreview: MessageId option
      preview: (MessageId * Part list option) option
      extendsCachedHead: bool
      suffix: Message list
      queued: Message list }

/// Shared persistent storage for Sessions, messages, and tasks.
type Store
    private
    (
        directory: string,
        writeConnection: SqliteConnection,
        readConnection: SqliteConnection,
        observationConnection: SqliteConnection,
        shared: FileStream
    ) =
    let writeGate = obj ()
    let readGate = obj ()
    let observationGate = obj ()
    let historyGate = obj ()
    let historyShutdown = new CancellationTokenSource()
    let historyAdmissions = new CountdownEvent(1)
    let historySlots = new SemaphoreSlim(2, 2)
    let mutable activeHistoryQueries = 0
    let mutable queuedHistoryReaders = 0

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

    static let openReader directory =
        let connection = connect directory SqliteOpenMode.ReadOnly

        try
            connection.Open()
            use pragmas = connection.CreateCommand()
            pragmas.CommandText <- "PRAGMA busy_timeout = 10000; PRAGMA query_only = ON;"
            pragmas.ExecuteNonQuery() |> ignore
            connection
        with _ ->
            connection.Dispose()
            reraise ()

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

    let hasQueuedIn transaction (SessionId id) requiringStep =
        query
            transaction
            """SELECT 1 FROM messages WHERE session_id = @session AND queued = 1
               AND (@requiringStep = 0 OR kind <> 'harness') LIMIT 1;"""
            [ "@session", box id; "@requiringStep", box requiringStep ]
            ignore
        |> List.isEmpty
        |> not

    let validateBinding (current: Session) (next: Settings) =
        if current.workspaceWrite && next.directory <> current.settings.directory then
            Error "A writable child Session is bound to its original workdir."
        else
            Ok next

    member internal _.ActiveHistoryQueries = Volatile.Read(&activeHistoryQueries)

    member internal _.QueuedHistoryReaders = Volatile.Read(&queuedHistoryReaders)

    member internal _.QueryHistory(current: Session, sql, maxChars, cancellation: CancellationToken) =
        let clock = Diagnostics.Stopwatch.StartNew()

        let admission =
            lock historyGate (fun () ->
                if historyShutdown.IsCancellationRequested then
                    None
                else
                    let source =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, historyShutdown.Token)

                    source.CancelAfter HistoryQuery.deadline
                    historyAdmissions.AddCount()
                    Some source)

        match admission with
        | None -> Error "Store is closed."
        | Some source ->
            use timeout = source

            let interrupted () =
                timeout.IsCancellationRequested || clock.Elapsed >= HistoryQuery.deadline

            try
                let acquired =
                    Interlocked.Increment(&queuedHistoryReaders) |> ignore

                    try
                        historySlots.Wait(max TimeSpan.Zero (HistoryQuery.deadline - clock.Elapsed), timeout.Token)
                    finally
                        Interlocked.Decrement(&queuedHistoryReaders) |> ignore
                        historyAdmissions.Signal() |> ignore

                if acquired then
                    try
                        if interrupted () then
                            Error "History query interrupted."
                        else
                            HistoryQuery.run
                                (Path.Combine(directory, "agent.sqlite"))
                                current
                                sql
                                maxChars
                                timeout.Token
                                interrupted
                                &activeHistoryQueries
                    finally
                        historySlots.Release() |> ignore
                else
                    Error "History query interrupted."
            with :? OperationCanceledException when timeout.IsCancellationRequested ->
                Error "History query interrupted."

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
                if found <> 0L && found <> 1L && found <> schemaVersion then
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
                elif found = 1L then
                    execute
                        transaction
                        $"ALTER TABLE messages ADD COLUMN last_todo_id TEXT; PRAGMA user_version = %d{schemaVersion};"
                        []
                    |> ignore

                transaction.Commit()

            let readConnection = openReader directory

            try
                let observationConnection = openReader directory

                try
                    new Store(directory, writeConnection, readConnection, observationConnection, shared)
                with _ ->
                    observationConnection.Dispose()
                    reraise ()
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

    member internal _.SessionDepth(current: Session) =
        if current.parent.IsNone then
            0
        else
            read (fun transaction -> sessionDepthIn transaction current)

    member internal _.ChargingSessions(id) =
        read (fun transaction ->
            sessionIn transaction id
            |> Option.map (fun current ->
                let root =
                    if current.root = current.id then
                        current
                    else
                        (sessionIn transaction current.root).Value

                current, root))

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
                change current.settings
                |> validateBinding current
                |> Result.bind (fun next ->
                    if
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

                        Ok()))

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

    member internal _.AppendTurnResults(session, replies, now, ?cancelled, ?notice, ?completed) =
        write (fun transaction ->
            let current = sessionIn transaction session |> Option.get

            for id in defaultArg cancelled [] do
                setTaskState transaction id (TaskState.Done Outcome.Cancelled) now

            for id, outcome in defaultArg completed [] do
                let taskOutcome =
                    match outcome with
                    | Outcome.Returned [ Part.TodoList items ] ->
                        Outcome.Returned [ Part.Text(TodoItem.confirmation items) ]
                    | _ -> outcome

                setTaskState transaction id (TaskState.Done taskOutcome) now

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
                | None ->
                    let (SessionId id) = session

                    let full =
                        query transaction """SELECT count(*) FROM
                               (SELECT 1 FROM messages WHERE session_id = @session AND queued > 0 AND queued = 1
                                AND client_id IS NOT NULL LIMIT 64);""" [ "@session", box id ] (fun reader ->
                            reader.GetInt64 0 = 64L)
                        |> List.exactlyOne

                    if full then
                        Error "Too many queued inputs for this Session; wait for the current turn or interrupt it."
                    else
                        Ok(queueMessage transaction session 1L client None body now))

    member internal _.QueueWhenIdle(SessionId id as session, body, now, client: ClientRequest, binding, budget, busy) =
        write (fun transaction ->
            match byClientId transaction session client.id with
            | Some(existing, digest) when digest = Some client.digest -> Ok(existing, None)
            | Some _ -> Error "This request ID was already used for different content."
            | None ->
                match sessionIn transaction session with
                | None -> Error "The Session does not exist."
                | Some current when current.closed -> Error "The Session is closed."
                | Some _ when
                    busy
                    || hasQueuedIn transaction session false
                    || hasUnfinishedIn transaction session
                    ->
                    Error "The Session is busy."
                | Some current ->
                    let settings =
                        match binding with
                        | None -> Ok current.settings
                        | Some change -> change current.settings |> Result.bind (validateBinding current)

                    settings
                    |> Result.map (fun next ->
                        if next <> current.settings || budget <> None then
                            execute
                                transaction
                                "UPDATE sessions SET settings = @settings, budget = COALESCE(@budget, budget) WHERE id = @id;"
                                [ "@settings", box (Json.write next)
                                  "@budget", optional budget
                                  "@id", box id ]
                            |> ignore

                        let stored =
                            match body with
                            | MessageBody.Input(Source.User, _) ->
                                let stored =
                                    insertMessage transaction session current.head 0L (Some client) None body now

                                setHead transaction session stored.message (needsRecovery body)
                                stored
                            | _ -> queueMessage transaction session 1L (Some client) None body now

                        stored, Some(current, next)))

    // An unmounted channel receipt cannot attach as ordinary input, including after restart.
    member internal _.QueueIsolated(session, parts, now, ?receipt) =
        write (fun transaction ->
            let body = MessageBody.Input(Source.User, parts)

            match receipt with
            | Some id -> queueMessageWithId id transaction session 2L None None body now
            | None -> queueMessage transaction session 2L None None body now)

    member _.HasAttachedInput(SessionId session, MessageId message) =
        read (fun transaction ->
            query
                transaction
                "SELECT 1 FROM messages WHERE session_id = @session AND id = @message AND queued = 0 AND kind = 'user';"
                [ "@session", box session; "@message", box message ]
                ignore
            |> List.isEmpty
            |> not)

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
                                         (SELECT last_background_id FROM messages WHERE id = @parent)),
                                     last_todo_id = (SELECT last_todo_id FROM messages WHERE id = @parent)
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

    member internal _.HasQueued(id, ?requiringStep: bool) =
        read (fun transaction -> hasQueuedIn transaction id (defaultArg requiringStep false))

    member internal _.HasObservedMessages(SessionId id) =
        read (fun transaction ->
            query transaction """SELECT EXISTS(
                    SELECT 1 FROM messages WHERE session_id = @session AND kind NOT IN ('summary', 'notice')
                );""" [ "@session", box id ] (fun reader -> reader.GetBoolean 0)
            |> List.exactlyOne)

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

    /// Whether an attached message is on the Session's active head-to-root path.
    member _.IsOnBranch(SessionId session, MessageId message) : bool =
        read (fun transaction -> isOnBranch transaction (SessionId session) None true (MessageId message))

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
                                     AND b.depth > COALESCE((SELECT MAX(depth) FROM branch
                                         WHERE kind = 'assistant' AND depth < (SELECT depth FROM branch WHERE id = @message)), -1)
                                     AND b.kind = 'result' AND json_extract(m.body, @resultCall) = @call
                                   ORDER BY b.depth DESC LIMIT 1;""")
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

    member _.ReadConversation(id, after, position, around, pageSize, select, project) =
        read (fun transaction ->
            match sessionIn transaction id with
            | None -> Error "Session is unavailable."
            | Some session when
                (position |> Option.exists (validPosition transaction session after >> not))
                || (after > 0L && not (visibleAt transaction id after))
                ->
                Error "Conversation path changed; refresh the Session before reading history."
            | Some session ->
                let window =
                    conversationWindow transaction session after position around pageSize select

                Ok(project window (pageTasks transaction id)))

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

    member internal _.TodosAt(head: MessageId option) =
        if head.IsNone then
            None
        else
            read (fun transaction -> todosAtIn transaction head)

    /// Metadata and current context for one Session from the same committed snapshot.
    member _.ObserveActive(SessionId id) =
        read (fun transaction ->
            query
                transaction
                ($"SELECT %s{sessionColumns}, last_activity_at, %s{previewColumn}, "
                 + todoColumn "sessions.head_id"
                 + " FROM sessions WHERE id = @id;")
                [ "@id", box id; "@parts", box inputPartsPath ]
                readSummaryRow
            |> List.tryHead
            |> Option.map (fun ((session, _, _, _) as row) ->
                metadata (unfinishedTasksIn transaction session.id) row,
                pathIn transaction session.id session.head false false
                @ queuedIn transaction session.id))

    member internal _.ReadSessionObservation(SessionId id as sessionId, cached: AttachedObservation option) =
        read (fun transaction ->
            query
                transaction
                $"SELECT %s{sessionColumns}, last_activity_at, first_user_id FROM sessions WHERE id = @id;"
                [ "@id", box id ]
                (fun reader -> readSession reader, ofUnix (reader.GetInt64 12), text reader 13 |> Option.map MessageId)
            |> List.tryHead
            |> Option.map (fun (session, lastActivity, indexedPreview) ->
                let sameHead = cached |> Option.filter (fun entry -> entry.head = session.head)

                let queuedPreview =
                    match sameHead with
                    | Some { firstUserId = Some _ } -> None
                    | _ ->
                        query
                            transaction
                            $"SELECT %s{queuedPreviewColumn} FROM sessions WHERE id = @id;"
                            [ "@id", box id ]
                            (fun reader -> text reader 0 |> Option.map MessageId)
                        |> List.exactlyOne

                { session = session
                  depth = sessionDepthIn transaction session
                  lastActivityAt = lastActivity
                  unfinishedTasks = unfinishedTasksIn transaction sessionId
                  todos =
                    match sameHead with
                    | Some entry -> entry.todos
                    | None -> todosAtIn transaction session.head
                  indexedPreview = indexedPreview
                  queuedPreview = queuedPreview
                  queuedIds = queuedIdsIn transaction sessionId }))

    /// Follow the captured head and message IDs on a reader independent of scheduling reads.
    member internal _.ReadObservationMessages
        (snapshot: SessionObservationMetadata, cached: AttachedObservation option, cachedPreview, missingQueued)
        =
        transact observationGate observationConnection true (fun transaction ->
            let current = snapshot.session
            let cachedHead = cached |> Option.bind _.head
            let suffix = attachedSuffixIn transaction current.id current.head cachedHead

            let extendsCachedHead =
                cached.IsSome
                && (current.head = cachedHead
                    || (match suffix with
                        | { body = MessageBody.Summary _ } :: _
                        | [] -> false
                        | first :: _ -> first.parent = cachedHead))

            let queued = missingQueued |> List.choose (messageByIdIn transaction current.id)

            if
                (current.head <> cachedHead && current.head.IsSome && suffix.IsEmpty)
                || queued.Length <> List.length missingQueued
            then
                None
            else
                let attachedPreview =
                    match cached with
                    | Some entry when current.head = cachedHead -> entry.firstUserId
                    | Some entry when extendsCachedHead -> entry.firstUserId |> Option.orElse snapshot.indexedPreview
                    | _ when current.parent.IsNone -> snapshot.indexedPreview
                    | _ -> attachedPreviewIdIn transaction current snapshot.indexedPreview

                let previewId = attachedPreview |> Option.orElse snapshot.queuedPreview

                let preview =
                    match previewId, cachedPreview with
                    | None, _ -> Some None
                    | Some id, Some(cachedId, _) when id = cachedId -> Some cachedPreview
                    | Some id, _ ->
                        let readParts =
                            List.tryPick (fun (message: Message) ->
                                match message.body with
                                | MessageBody.Input(_, parts) when message.id = id -> Some parts
                                | _ -> None)

                        match readParts queued |> Option.orElseWith (fun () -> readParts suffix) with
                        | Some parts -> Some(Some(id, Some parts))
                        | None -> previewPartsIn transaction id |> Option.map (fun parts -> Some(id, parts))

                preview
                |> Option.map (fun parts ->
                    { attachedPreview = attachedPreview
                      preview = parts
                      extendsCachedHead = extendsCachedHead
                      suffix = suffix
                      queued = queued }))

    member _.ObserveSummaries(?includeClosed: bool) =
        read (fun transaction ->
            let select =
                $"SELECT %s{sessionColumns}, last_activity_at, %s{previewColumn}, "
                + todoColumn "sessions.head_id"
                + " FROM sessions"

            let openSessions = select + " WHERE closed = 0"

            let sessions =
                if defaultArg includeClosed true then
                    openSessions + " UNION ALL " + select + " WHERE closed = 1"
                else
                    openSessions

            let rows =
                query
                    transaction
                    (sessions + " ORDER BY last_activity_at DESC;")
                    [ "@parts", box inputPartsPath ]
                    readSummaryRow

            let tasks =
                unfinishedTasksBySession transaction (rows |> List.map (fun (session, _, _, _) -> session.id))

            rows
            |> List.map (fun ((session, _, _, _) as row) ->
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
        write (fun transaction ->
            let removed =
                query transaction """WITH RECURSIVE tree(id, depth) AS (
                           SELECT id, 0 FROM sessions WHERE id = @id
                           UNION ALL SELECT s.id, t.depth + 1 FROM sessions s JOIN tree t ON s.parent_id = t.id)
                       SELECT id FROM tree ORDER BY depth DESC;""" [ "@id", box id ] (fun reader -> reader.GetString 0)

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

    member internal this.DeleteDirectories(ids) =
        let failures =
            ids
            |> List.choose (fun id ->
                let path = this.SessionDirectory id

                try
                    Directory.Delete(path, true)
                    None
                with
                | :? DirectoryNotFoundException when not (Directory.Exists path || File.Exists path) -> None
                | :? IOException
                | :? UnauthorizedAccessException as failure -> Some failure)

        match failures with
        | [] -> Ok()
        | first :: _ -> Error first

    /// Deletes a Session, its descendants, and their files.
    member internal this.Delete(id) =
        lock writeGate (fun () ->
            let ids = id :: (this.Descendants id |> List.map _.id)

            match this.DeleteDirectories ids with
            | Ok() -> this.DeleteRows id
            | Error failure -> raise failure)

    interface IDisposable with
        member _.Dispose() =
            lock historyGate (fun () ->
                if not historyShutdown.IsCancellationRequested then
                    historyShutdown.Cancel()
                    // Wait for queued callers to leave Wait before draining permits held by private readers.
                    historyAdmissions.Signal() |> ignore
                    historyAdmissions.Wait()
                    historySlots.Wait()
                    historySlots.Wait()
                    historyAdmissions.Dispose()
                    historySlots.Dispose()
                    historyShutdown.Dispose()

                    try
                        lock readGate readConnection.Dispose
                    finally
                        try
                            try
                                lock observationGate observationConnection.Dispose
                            finally
                                lock writeGate writeConnection.Dispose
                        finally
                            shared.Dispose())
