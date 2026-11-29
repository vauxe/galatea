namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite
open StoreSql

module internal StoreMessages =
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

    let queuedIn transaction (SessionId id) =
        query
            transaction
            $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued > 0 AND queued = 1 ORDER BY seq;"
            [ "@session", box id ]
            readMessage

    let queueFromAgent transaction child origin parent prompt now =
        let body = MessageBody.Input(Source.Agent parent, [ Part.Text prompt ])
        queueMessage transaction child 1L None (Some origin) body now
