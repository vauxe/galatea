namespace Galatea.Agent

open System
open System.IO
open System.Collections.Generic
open Microsoft.Data.Sqlite
open StoreSql

[<RequireQualifiedAccess>]
type ConversationSegment =
    | Attached
    | Queued

type ConversationAnchor =
    {
        message: MessageId
        segment: ConversationSegment
    }

type ConversationPosition =
    {
        tip: MessageId option
        watermark: int64
        afterOnTip: bool
        before: ConversationAnchor
        checkpoint: ConversationAnchor option
    }

type ConversationWindow =
    {
        tip: MessageId option
        watermark: int64
        afterOnTip: bool
        newestFirst: (StoredMessage * ConversationAnchor option) list
        continuation: (ConversationAnchor * ConversationAnchor option) option
    }

module internal StoreMessages =
    let readMessage (reader: SqliteDataReader) : Message =
        {
            id = MessageId(reader.GetString 0)
            session = SessionId(reader.GetString 1)
            parent = text reader 2 |> Option.map MessageId
            at = ofUnix (reader.GetInt64 3)
            body = StoreJson.decodeBody (reader.GetString 4)
        }

    let messageColumns = "id, session_id, parent_id, created_at, body"

    let storedMessageColumns = messageColumns + ", seq, queued, non_interactive"

    let readStoredMessage (reader: SqliteDataReader) =
        {
            sequence = reader.GetInt64 5
            queued = reader.GetInt64 6 <> 0L
            nonInteractive = reader.GetBoolean 7
            message = readMessage reader
        }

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

    [<RequireQualifiedAccess>]
    type Admission =
        | Client of ClientRequest
        | Delegated of task: TaskId * origin: MessageId * nonInteractive: bool
        | Internal of origin: MessageId option

    let insertMessageWithId
        indexPreview
        (MessageId id)
        transaction
        (SessionId session)
        parent
        queued
        admission
        body
        (at: DateTimeOffset)
        =
        let kind = MessageClassification.kind body

        let client, origin, nonInteractive =
            match admission with
            | Admission.Client request -> Some request, None, request.nonInteractive
            | Admission.Delegated(_, origin, nonInteractive) -> None, Some origin, nonInteractive
            | Admission.Internal origin -> None, origin, false

        let sequence =
            query
                transaction
                """INSERT INTO messages(id, session_id, parent_id, client_id, client_digest, non_interactive, origin_id, queued,
                       kind, has_error, body, created_at, run_state, first_user_id, last_background_id, background_task_id, last_todo_id)
                   VALUES (@id, @session, @parent, @client, @digest, @nonInteractive, @origin, @queued, @kind, @error, @body, @at,
                       CASE WHEN @client IS NOT NULL AND @kind='user' THEN
                           CASE WHEN @queued=1 THEN 'queued' ELSE 'active' END END,
                       coalesce((SELECT first_user_id FROM messages WHERE id = @parent),
                           CASE WHEN @preview THEN @id END),
                       CASE WHEN @background IS NOT NULL THEN @id
                            ELSE (SELECT last_background_id FROM messages WHERE id = @parent) END,
                       @background,
                       CASE WHEN @todo AND @queued = 0 THEN @id
                            ELSE (SELECT last_todo_id FROM messages WHERE id = @parent) END) RETURNING seq;"""
                [
                    "@id", box id
                    "@session", box session
                    "@parent", optional (parent |> Option.map (fun (MessageId p) -> p))
                    "@client", optional (client |> Option.map _.id)
                    "@nonInteractive", box nonInteractive
                    "@digest", optional (client |> Option.map _.digest)
                    "@origin", optional (origin |> Option.map (fun (MessageId id) -> id))
                    "@queued", box queued
                    "@preview",
                    box (
                        indexPreview
                        && (match body with
                            | MessageBody.Input(Source.User, _) -> true
                            | MessageBody.Input(Source.Peer(PeerOrigin.Session _), _) -> Option.isSome origin
                            | _ -> false)
                    )
                    "@kind", box (MessageKind.name kind)
                    "@background", optional (backgroundTaskId body)
                    "@todo", box (StoredTodo.ofBody body).IsSome
                    "@error", box (MessageClassification.hasError body)
                    "@body", box (StoreJson.encodeBody body)
                    "@at", box (toUnix at)
                ]
                (fun reader -> reader.GetInt64 0)
            |> List.exactlyOne

        execute
            transaction
            "INSERT INTO messages_fts(rowid, body_text) VALUES (@seq, @bodyText);"
            [ "@seq", box sequence; "@bodyText", box (Transcript.formatBody body) ]
        |> ignore

        {
            sequence = sequence
            queued = queued <> 0L
            nonInteractive = nonInteractive
            message =
                {
                    id = MessageId id
                    session = SessionId session
                    parent = parent
                    at = at
                    body = body
                }
        }

    let insertMessage transaction session parent queued admission body at =
        let id =
            match admission with
            | Admission.Delegated(TaskId call, _, _) -> MessageId call
            | Admission.Client _
            | Admission.Internal _ -> MessageId(newId ())

        insertMessageWithId true id transaction session parent queued admission body at

    let setHead transaction (SessionId session) (message: Message) dirty =
        let (MessageId head) = message.id

        execute
            transaction
            """UPDATE sessions SET head_id = @head, last_activity_at = @at,
                   first_user_id = (SELECT first_user_id FROM messages WHERE id = @head),
                   needs_recovery = max(needs_recovery, @dirty) WHERE id = @id;"""
            [
                "@head", box head
                "@at", box (toUnix message.at)
                "@dirty", box (if dirty then 1L else 0L)
                "@id", box session
            ]
        |> ignore

    let queueMessage transaction (SessionId id as session) queued admission body now =
        let stored = insertMessage transaction session None queued admission body now

        execute
            transaction
            """UPDATE sessions SET last_activity_at = @at,
                   needs_recovery = max(needs_recovery, @dirty) WHERE id = @id;"""
            [
                "@at", box (toUnix now)
                "@dirty", box (if needsRecovery body then 1L else 0L)
                "@id", box id
            ]
        |> ignore

        stored


    let byClientId transaction (SessionId session) (clientId: string) =
        query
            transaction
            $"SELECT %s{storedMessageColumns}, client_digest FROM messages WHERE session_id = @session AND client_id = @client;"
            [ "@session", box session; "@client", box clientId ]
            (fun reader -> readStoredMessage reader, text reader 8)
        |> List.tryHead

    let replayReceipt transaction session (request: ClientRequest) =
        match byClientId transaction session request.id with
        | Some(stored, digest) when digest = Some request.digest -> Ok(Some stored)
        | Some _ -> Error "This request ID was already used for different content."
        | None ->
            if
                hasRow
                    transaction
                    """SELECT 1 FROM messages WHERE client_id=@id
                      UNION ALL SELECT 1 FROM retired_commands WHERE id=@id LIMIT 1;"""
                    [ "@id", box request.id ]
            then
                Error "This command was already used in another or deleted Session."
            else
                Ok None

    let validHead transaction (SessionId id) head =
        head
        |> Option.forall (fun (MessageId message) ->
            hasRow
                transaction
                "SELECT 1 FROM messages WHERE id = @head AND session_id = @session AND queued = 0;"
                [ "@head", box message; "@session", box id ])

    let invalidHead = "The rewind target must be an attached message in this Session."

    let inputOffBranch = "The input is not on the active conversation path."

    let moveHead transaction (SessionId id as session) head detached =
        if not (validHead transaction session head) then
            invalidArg (nameof head) invalidHead

        for MessageId message in detached do
            execute
                transaction
                """UPDATE messages SET report_to=NULL, queued=CASE WHEN run_state IS NULL THEN 0 ELSE 1 END,
                   run_state=CASE WHEN run_state IS NOT NULL THEN 'held' END
                   WHERE id = @id AND session_id = @session AND queued = 1;"""
                [ "@id", box message; "@session", box id ]
            |> ignore

        // A rewind can expose a call or a background handle whose repair was on the abandoned branch.
        execute
            transaction
            """UPDATE sessions SET head_id = @head,
                   parent_reported_id = CASE
                       WHEN closed = 0 AND parent_id IS NOT NULL
                           AND (@head IS NULL OR (head_id IS NOT @head AND
                               (SELECT kind FROM messages WHERE id = @head) IN ('assistant', 'summary', 'notice')))
                       THEN @head ELSE parent_reported_id END,
                   first_user_id = (SELECT first_user_id FROM messages WHERE id = @head),
                   last_activity_at = coalesce(
                       (SELECT created_at FROM messages WHERE id = @head AND session_id = @id), created_at),
                   needs_recovery = CASE
                       WHEN @head IS NOT NULL AND (head_id IS NOT @head OR @detached = 1) THEN 1
                       ELSE needs_recovery END
               WHERE id = @id;"""
            [
                "@head", optional (head |> Option.map (fun (MessageId message) -> message))
                "@detached", box (if List.isEmpty detached then 0L else 1L)
                "@id", box id
            ]
        |> ignore

    let forkFiles (messages: Message list) =
        let parts =
            List.choose (function
                | Part.Image(file, _)
                | Part.Saved(file, _)
                | Part.Diff(_, Some file) -> Some(file, false)
                | _ -> None)

        messages
        |> List.collect (fun message ->
            match message.body with
            | MessageBody.Input(_, content)
            | MessageBody.Assistant { parts = content }
            | MessageBody.Result(_, TaskReply.Finished(Outcome.Returned content)) -> parts content
            | MessageBody.Result(_, TaskReply.Started(_, file)) -> [ file, true ]
            | _ -> [])
        |> List.distinct

    let copyForkFiles copy source destination files =
        for FileRef relative, optionalOutput in files do
            let segments = relative.Split([| '/'; '\\' |])

            if
                Path.IsPathRooted relative
                || segments |> Array.exists (fun part -> part = "" || part = "." || part = "..")
            then
                raise (InvalidDataException "Invalid Session file reference.")

            let mutable fromPath = source

            for part in segments do
                fromPath <- Path.Combine(fromPath, part)

                if not (isNull (FileInfo(fromPath).LinkTarget)) then
                    raise (InvalidDataException "A Session file reference crosses a symbolic link.")

            let target = Path.Combine(destination, relative)

            if not (File.Exists target) && (not optionalOutput || File.Exists fromPath) then
                Directory.CreateDirectory(Path.GetDirectoryName target |> nonNull) |> ignore
                copy (fromPath, target)

    let private forkBodies origin (messages: Message list) =
        let copy (message: Message) (answered: Set<string>, bodies) =
            let nextAnswered, tail =
                match message.body with
                | MessageBody.Result(id, _) -> answered.Add id, bodies
                | MessageBody.Summary _ -> Set.empty, bodies
                | MessageBody.Assistant turn ->
                    let missing =
                        turn.calls
                        |> List.filter (fun call -> not (answered.Contains call.id))
                        |> List.map (fun call ->
                            let outcome =
                                Outcome.Unknown "No result was recorded in the source Session at the fork point."

                            MessageBody.Result(call.id, TaskReply.Finished outcome), None, message.at)

                    if missing.IsEmpty then
                        Set.empty, bodies
                    else
                        // Keep recorded replies together and finish this turn before any queued input.
                        let replies =
                            bodies
                            |> Seq.takeWhile (function
                                | MessageBody.Result _, _, _ -> true
                                | _ -> false)
                            |> Seq.length

                        Set.empty, List.insertManyAt replies missing bodies
                | _ -> answered, bodies

            nextAnswered, (message.body, origin message, message.at) :: tail

        List.foldBack copy messages (Set.empty, []) |> snd

    let private appendBodies indexPreview transaction session parent bodies =
        let mutable head = parent
        let mutable dirty = false

        let appended =
            [
                for body, origin, now in bodies do
                    let message =
                        insertMessageWithId
                            indexPreview
                            (MessageId(newId ()))
                            transaction
                            session
                            head
                            0L
                            (Admission.Internal origin)
                            body
                            now

                    head <- Some message.message.id
                    dirty <- dirty || needsRecovery body
                    yield message
            ]

        appended
        |> List.tryLast
        |> Option.iter (fun stored -> setHead transaction session stored.message dirty)

        appended

    let appendAfter transaction session parent bodies =
        appendBodies true transaction session parent bodies

    let appendRootFork tx session path =
        let origin (message: Message) =
            match message.body with
            | MessageBody.Assistant { calls = [] } ->
                let (MessageId answer) = message.id
                // Propagate the original run key across further forks, even after the first root is gone.
                query
                    tx
                    """SELECT coalesce(origin_id, (SELECT id FROM messages WHERE answer_id=@answer))
                       FROM messages WHERE id=@answer AND kind='assistant'"""
                    [ "@answer", box answer ]
                    (fun row -> text row 0)
                |> List.tryPick id
                |> Option.map MessageId
            | _ -> None

        appendAfter tx session None (forkBodies origin path) |> ignore

    let appendChildFork tx child path =
        // The copied history is context. The new delegation supplies the child preview.
        appendBodies false tx child None (forkBodies (fun _ -> None) path) |> ignore
        // A crash before activation must not report the copied context as a child answer.
        let (SessionId id) = child

        execute tx "UPDATE sessions SET parent_reported_id=head_id WHERE id=@id" [ "@id", box id ]
        |> ignore

    let branchThrough stop =
        """WITH RECURSIVE branch(id, parent_id, depth, kind, seq) AS (
            SELECT id, parent_id, 0, kind, seq FROM messages
            WHERE id = CASE WHEN @active = 1 THEN (SELECT head_id FROM sessions WHERE id = @session) ELSE @head END
              AND session_id = @session AND queued = 0
            UNION ALL
            SELECT m.id, m.parent_id, b.depth + 1, m.kind, m.seq
            FROM branch b JOIN messages m ON m.id = b.parent_id
            WHERE (@through_summary = 1 OR b.kind <> 'summary') AND m.session_id = @session AND m.queued = 0"""
        + stop
        + ")"

    let branch = branchThrough ""

    let branchParameters (SessionId id) head throughSummary active =
        [
            "@session", box id
            "@head", optional (head |> Option.map (fun (MessageId message) -> message))
            "@through_summary", box (if throughSummary then 1L else 0L)
            "@active", box (if active then 1L else 0L)
        ]

    let private pathQuery stop tail =
        branchThrough stop
        + """ SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body
              FROM branch b CROSS JOIN messages m ON m.id = b.id """
        + tail

    let private path = pathQuery "" "ORDER BY b.depth DESC;"

    let pathIn transaction session head throughSummary active =
        query transaction path (branchParameters session head throughSummary active) readMessage

    let private recent = pathQuery " AND b.depth + 1 < @limit" "ORDER BY b.depth;"

    let recentBranchIn transaction session head (limit: int) =
        query transaction recent (("@limit", box limit) :: branchParameters session head true false) readMessage

    let private recovery =
        pathQuery " AND b.kind <> 'assistant'" "WHERE b.kind IN ('assistant', 'result') ORDER BY b.depth DESC;"

    let activeRecoveryMessages transaction session =
        query transaction recovery (branchParameters session None true true) readMessage

    let private suffix =
        pathQuery " AND b.parent_id IS NOT @stop" "ORDER BY b.depth DESC;"

    let attachedSuffixIn transaction session (head: MessageId option) cachedHead =
        if head = cachedHead || head.IsNone then
            []
        else
            match cachedHead with
            | Some(MessageId stop) ->
                query transaction suffix (("@stop", box stop) :: branchParameters session head false false) readMessage
            | None -> pathIn transaction session head false false

    let private queuedRows transaction (SessionId id) columns restriction read =
        query
            transaction
            $"SELECT %s{columns} FROM messages WHERE session_id = @session AND queued = 1%s{restriction} ORDER BY seq;"
            [ "@session", box id ]
            read

    let queuedIn transaction session =
        queuedRows transaction session messageColumns "" readMessage

    let queuedContextIn transaction session =
        queuedRows transaction session messageColumns " AND run_state IS NULL" readMessage

    let queuedIdsIn transaction session =
        queuedRows transaction session "id" "" (fun reader -> MessageId(reader.GetString 0))

    let queuedReportsIn transaction session =
        queuedRows transaction session messageColumns " AND kind = 'task'" readMessage

    let reserveParent tx (MessageId input) (SessionId parent) =
        execute
            tx
            "UPDATE messages SET report_to=@parent WHERE id=@input"
            [ "@parent", box parent; "@input", box input ]
        |> ignore

    let queueFromAgent transaction task child origin parent prompt nonInteractive now =
        let body =
            MessageBody.Input(Source.Peer(PeerOrigin.Session parent), [ Part.Text prompt ])

        let stored =
            queueMessage transaction child 1L (Admission.Delegated(task, origin, nonInteractive)) body now

        reserveParent transaction stored.message.id parent
        stored


    let isOnBranch transaction session head active (MessageId message) =
        hasRow
            transaction
            (branch + " SELECT 1 FROM branch WHERE id = @message LIMIT 1;")
            (("@message", box message) :: branchParameters session head true active)

    let visibleAfter transaction (SessionId session as id) (sequence: int64) frozenTip currentHead =
        query
            transaction
            "SELECT id, queued FROM messages WHERE session_id = @session AND seq = @sequence;"
            [ "@session", box session; "@sequence", box sequence ]
            (fun reader -> MessageId(reader.GetString 0), reader.GetInt64 1)
        |> List.tryPick (function
            | _, 1L -> Some false
            | message, 0L when isOnBranch transaction id frozenTip false message -> Some true
            | message, 0L when currentHead <> frozenTip && isOnBranch transaction id currentHead false message ->
                Some false
            | _ -> None)

    let private visibleWatermark transaction (session: Session) =
        let (SessionId id) = session.id

        let latest =
            query
                transaction
                "SELECT id, seq, queued FROM messages WHERE session_id = @session ORDER BY seq DESC LIMIT 1;"
                [ "@session", box id ]
                (fun reader -> MessageId(reader.GetString 0), reader.GetInt64 1, reader.GetInt64 2)
            |> List.tryHead

        match latest with
        | None -> 0L
        | Some(message, sequence, queued) when
            queued = 1L
            || Some message = session.head
            || isOnBranch transaction session.id None true message
            ->
            sequence
        | Some _ ->
            query
                transaction
                (branch
                 + """ SELECT max(seq) FROM (
                       SELECT seq FROM branch
                       UNION ALL
                       SELECT seq FROM messages WHERE session_id = @session AND queued = 1
                   );""")
                (branchParameters session.id None true true)
                (fun reader -> integer reader 0 |> Option.defaultValue 0L)
            |> List.exactlyOne

    let pageAnchor (stored: StoredMessage) =
        {
            message = stored.message.id
            segment =
                if stored.queued then
                    ConversationSegment.Queued
                else
                    ConversationSegment.Attached
        }

    let private anchorRow transaction (SessionId session) (MessageId message) =
        query
            transaction
            "SELECT parent_id, seq, queued FROM messages WHERE id = @id AND session_id = @session;"
            [ "@id", box message; "@session", box session ]
            (fun reader -> text reader 0 |> Option.map MessageId, reader.GetInt64 1, reader.GetInt64 2)
        |> List.tryHead

    let validPosition transaction (session: Session) after issued (position: ConversationPosition) =
        let onFrozenBranch = isOnBranch transaction session.id position.tip false

        let withinBounds seq =
            seq > after && seq <= position.watermark

        let validAnchor anchor =
            match anchor.segment, anchorRow transaction session.id anchor.message with
            | ConversationSegment.Queued, Some(_, seq, 1L) -> session.head = position.tip && withinBounds seq
            | ConversationSegment.Attached, Some(_, seq, 0L) ->
                withinBounds seq && (issued || onFrozenBranch anchor.message)
            | _ -> false

        (position.tip = session.head
         || position.tip |> Option.forall (isOnBranch transaction session.id None true))
        && validAnchor position.before
        && Option.forall validAnchor position.checkpoint

    let private pageBounds (SessionId session) after watermark =
        [ "@session", box session; "@after", box after; "@watermark", box watermark ]

    let private queuedPage transaction session after watermark take maxSequence =
        query
            transaction
            $"SELECT %s{storedMessageColumns} FROM messages
              WHERE session_id = @session AND queued = 1
                AND seq > @after AND seq <= @watermark AND seq <= @maxSequence
              ORDER BY seq DESC LIMIT @take;"
            (pageBounds session after watermark
             @ [ "@maxSequence", box maxSequence; "@take", box take ])
            readStoredMessage

    let private attachedPage transaction session after watermark take head =
        query
            transaction
            (branch
             + """ SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body, b.seq, m.queued, m.non_interactive
                   FROM branch b CROSS JOIN messages m ON m.id = b.id
                   WHERE b.seq > @after AND b.seq <= @watermark LIMIT @take;""")
            (branchParameters session head true false
             @ [ "@after", box after; "@watermark", box watermark; "@take", box take ])
            readStoredMessage

    let private centeredAnchor transaction session tip after watermark (MessageId target as id) half =
        let withinBounds seq = seq > after && seq <= watermark

        match anchorRow transaction session id with
        | Some(_, seq, 1L) when withinBounds seq ->
            query
                transaction
                """SELECT id FROM messages WHERE session_id = @session AND queued = 1
                   AND seq > @after AND seq >= @targetSeq AND seq <= @watermark ORDER BY seq LIMIT @take;"""
                ([ "@targetSeq", box seq; "@take", box (half + 1) ]
                 @ pageBounds session after watermark)
                (fun reader ->
                    {
                        message = MessageId(reader.GetString 0)
                        segment = ConversationSegment.Queued
                    })
            |> List.tryLast
        | Some(_, seq, 0L) when withinBounds seq ->
            query
                transaction
                (branchThrough " AND b.id <> @target"
                 + """, ordered AS (
                        SELECT id, 1 AS segment, depth AS position FROM branch WHERE seq > @after AND seq <= @watermark
                        UNION ALL
                        SELECT id, 0, -seq FROM messages
                        WHERE session_id = @session AND queued = 1 AND seq > @after AND seq <= @watermark
                    ), ranked AS (
                        SELECT id, segment, row_number() OVER (ORDER BY segment, position) AS rank FROM ordered
                    )
                    SELECT id, segment FROM ranked
                    WHERE rank = max(1, (SELECT rank FROM ranked WHERE id = @target) - @half);""")
                (branchParameters session tip true false
                 @ [
                     "@after", box after
                     "@watermark", box watermark
                     "@target", box target
                     "@half", box half
                 ])
                (fun reader ->
                    {
                        message = MessageId(reader.GetString 0)
                        segment =
                            if reader.GetInt64 1 = 0L then
                                ConversationSegment.Queued
                            else
                                ConversationSegment.Attached
                    })
            |> List.tryHead
        | _ -> None

    let private centeredSearch pageSize target (selected: (StoredMessage * ConversationAnchor option) seq) =
        use iterator = selected.GetEnumerator()
        let first = ResizeArray<StoredMessage * ConversationAnchor option>()
        let newer = Queue<StoredMessage * ConversationAnchor option>()
        let mutable center = None

        while center.IsNone && iterator.MoveNext() do
            let stored = iterator.Current

            if first.Count < pageSize + 1 then
                first.Add stored

            if (fst stored).message.id = target then
                center <- Some stored
            else
                newer.Enqueue stored

                if newer.Count > pageSize / 2 then
                    newer.Dequeue() |> ignore

        match center with
        | None -> List.ofSeq first
        | Some stored ->
            let window = ResizeArray<StoredMessage * ConversationAnchor option>(newer)
            window.Add stored

            while window.Count < pageSize + 1 && iterator.MoveNext() do
                window.Add iterator.Current

            List.ofSeq window

    let conversationWindow
        transaction
        (session: Session)
        after
        (position: ConversationPosition option)
        afterOnTip
        around
        pageSize
        select
        =
        let tip, watermark =
            match position with
            | Some position -> position.tip, position.watermark
            | None -> session.head, visibleWatermark transaction session

        let before = position |> Option.map _.before

        let read start inclusive take =
            let queuedLimit, head =
                match start with
                | Some {
                           message = id
                           segment = ConversationSegment.Attached
                       } ->
                    let parent, _, _ = (anchorRow transaction session.id id).Value
                    None, (if inclusive then Some id else parent)
                | Some {
                           message = id
                           segment = ConversationSegment.Queued
                       } ->
                    let _, seq, _ = (anchorRow transaction session.id id).Value
                    Some(if inclusive then seq else seq - 1L), tip
                | None -> Some watermark, tip

            let queued =
                queuedLimit
                |> Option.map (queuedPage transaction session.id after watermark take)
                |> Option.defaultValue []

            let remaining = take - queued.Length

            if remaining > 0 && head.IsSome then
                queued @ attachedPage transaction session.id after watermark remaining head
            else
                queued

        let page =
            match select with
            | None ->
                let take = pageSize + 1

                let rows =
                    match before, around with
                    | None, Some target ->
                        let center =
                            centeredAnchor transaction session.id tip after watermark target (pageSize / 2)

                        read center true take
                    | _ -> read before false take

                Ok(rows |> List.map (fun row -> row, None), None)
            | Some filter ->
                let budget = 4096
                let mutable continuation = Ok None

                let selected =
                    seq {
                        let pending =
                            Dictionary<string, LinkedListNode<ConversationAnchor>>(StringComparer.Ordinal)

                        let outstanding = LinkedList<ConversationAnchor>()

                        let checkpoint = position |> Option.bind _.checkpoint
                        let mutable replayUntil = if checkpoint.IsSome then before else None
                        let mutable start = Option.orElse before checkpoint
                        let mutable inclusive = checkpoint.IsSome
                        let mutable remaining = budget
                        let mutable finished = false

                        let pendingAnchor () =
                            outstanding.First |> Option.ofObj |> Option.map _.Value

                        while not finished && remaining > 0 do
                            let size = min 32 remaining
                            let batch = read start inclusive size

                            for stored in batch do
                                let anchor = pageAnchor stored
                                let mutable selected = filter stored

                                match stored.message.body with
                                | MessageBody.Result(call, _) when selected ->
                                    match pending.TryGetValue call with
                                    | true, node -> outstanding.Remove node
                                    | _ -> ()

                                    pending[call] <- outstanding.AddLast anchor
                                | MessageBody.Assistant turn ->
                                    for call in turn.calls do
                                        match pending.TryGetValue call.id with
                                        | true, node ->
                                            pending.Remove(call.id) |> ignore
                                            outstanding.Remove node
                                            selected <- true
                                        | _ -> ()
                                | _ -> ()

                                remaining <- remaining - 1

                                match replayUntil with
                                | Some through when through = anchor ->
                                    replayUntil <- None
                                    remaining <- budget
                                | None when selected -> yield stored, pendingAnchor ()
                                | _ -> ()

                            finished <- batch.Length < size
                            start <- batch |> List.tryLast |> Option.map pageAnchor
                            inclusive <- false

                        if replayUntil.IsSome then
                            continuation <-
                                Error
                                    "A matched tool result spans more history than one search cursor can replay. Use session_query."
                        elif not finished && not (read start false 1).IsEmpty then
                            continuation <- Ok(start |> Option.map (fun anchor -> anchor, pendingAnchor ()))
                    }

                let rows =
                    match before, around with
                    | None, Some target -> centeredSearch pageSize target selected
                    | _ -> selected |> Seq.truncate (pageSize + 1) |> Seq.toList

                continuation |> Result.map (fun next -> rows, next)

        page
        |> Result.map (fun (rows, continuation) ->
            {
                tip = tip
                watermark = watermark
                afterOnTip = afterOnTip
                newestFirst = rows
                continuation = continuation
            })

    let attachQueued transaction (SessionId id as session) =
        // Context may precede one submission. Later inputs wait for its terminal disposition.
        let rows =
            query
                transaction
                $"SELECT %s{storedMessageColumns} FROM messages
                  WHERE session_id=@session AND queued=1 AND run_state IS NOT 'held'
                    AND NOT EXISTS (SELECT 1 FROM messages WHERE session_id=@session AND run_state IN ('active','private'))
                    AND seq <= coalesce((SELECT min(seq) FROM messages WHERE session_id=@session
                          AND queued=1 AND (run_state IN ('queued','held') OR kind IN ('peer','task'))),9223372036854775807)
                  ORDER BY seq"
                [ "@session", box id ]
                readStoredMessage

        match rows with
        | [] -> []
        | queued ->
            let mutable head = (StoreSessions.sessionIn transaction session |> Option.get).head

            let attached =
                [
                    for stored in queued do
                        let (MessageId message) = stored.message.id

                        execute
                            transaction
                            """UPDATE messages SET queued = 0, parent_id = @parent,
                                 run_state = CASE WHEN run_state='queued' THEN 'active' WHEN kind IN ('peer','task') THEN 'private' END,
                                 first_user_id = coalesce((SELECT first_user_id FROM messages WHERE id = @parent), first_user_id),
                                 last_background_id = coalesce(last_background_id,
                                     (SELECT last_background_id FROM messages WHERE id = @parent)),
                                 last_todo_id = (SELECT last_todo_id FROM messages WHERE id = @parent)
                             WHERE id = @id;"""
                            [
                                "@parent", optional (head |> Option.map (fun (MessageId p) -> p))
                                "@id", box message
                            ]
                        |> ignore

                        let parent = head
                        head <- Some stored.message.id

                        yield
                            { stored with
                                queued = false
                                message = { stored.message with parent = parent }
                            }
                ]

            let last = List.last attached

            let dirty =
                attached |> List.exists (fun stored -> needsRecovery stored.message.body)

            setHead transaction session last.message dirty
            attached
