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

[<RequireQualifiedAccess>]
type internal RoomDeliveryState =
    | Pending
    | Dispatched of through: int64

type internal RoomDelivery =
    { inputId: string
      roomId: string
      memberId: string
      sessionId: string
      batchId: string option
      state: RoomDeliveryState
      relayId: string
      remaining: int }

type internal RoomRelay = { id: string; remaining: int }

type internal RoomDeliveryPlan =
    { members: RoomMember list
      serial: bool
      relay: RoomRelay }

[<RequireQualifiedAccess>]
type internal RoomTurnOutcome =
    | Replied of RoomMember * string
    | Posted
    | Interrupted
    | Cancelled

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

    let write transaction sql parameters =
        use command = command transaction sql parameters
        command.ExecuteNonQuery()

    let execute tx sql parameters = write tx sql parameters |> ignore

    let now () =
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

    let parameter name value = name, box value

    let optional name value =
        name, (value |> Option.map box |> Option.defaultValue DBNull.Value)

    let roomId room = parameter "@room" room

    let text (reader: SqliteDataReader) index =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetString index)

    let parse parse value =
        parse value
        |> Result.defaultWith (fun detail -> raise (InvalidDataException detail))

    let members tx room =
        query tx """SELECT member_id, session_id, handle, chat_only, muted,
                       (SELECT count(*) FROM room_deliveries d
                        WHERE d.member_id = m.member_id AND d.through_seq IS NULL)
                FROM room_members m WHERE room_id = @room ORDER BY rowid;""" [ roomId room ] (fun reader ->
            { member_id = reader.GetString 0
              session_id = reader.GetString 1
              handle = reader.GetString 2
              chat_only = reader.GetBoolean 3
              muted = reader.GetBoolean 4
              state = None
              pending_wakes = reader.GetInt32 5
              turn_active = None
              question = None })

    let snapshot tx room =
        query tx """SELECT title, mode, archived, created_at, updated_at,
                       coalesce((SELECT max(seq) FROM room_messages WHERE room_id = @room), 0)
                FROM rooms WHERE id = @room;""" [ roomId room ] (fun reader ->
            { room_id = room
              title = reader.GetString 0
              mode = parse RoomMode.parse (reader.GetString 1)
              archived = reader.GetBoolean 2
              created_at = reader.GetInt64 3
              updated_at = reader.GetInt64 4
              latest_seq = reader.GetInt64 5
              members = [] })
        |> List.tryHead
        |> Option.map (fun row -> { row with members = members tx room })

    let required tx room =
        snapshot tx room
        |> Option.defaultWith (fun () -> invalidOp "Expected a stored room.")

    let get tx room =
        snapshot tx room |> ofOption "Room is unavailable."

    let touch tx room stamp =
        execute tx "UPDATE rooms SET updated_at = @now WHERE id = @room;" [ roomId room; parameter "@now" stamp ]

    let affected tx session =
        query
            tx
            "SELECT room_id FROM room_members WHERE session_id = @session ORDER BY room_id;"
            [ parameter "@session" session ]
            (fun reader -> reader.GetString 0)

    let insertMember tx room stamp (member_: RoomMember) =
        execute
            tx
            """INSERT INTO room_members(room_id, member_id, session_id, handle, chat_only, joined_at)
               VALUES (@room, @id, @session, @handle, @chat, @now);"""
            [ roomId room
              parameter "@id" member_.member_id
              parameter "@session" member_.session_id
              parameter "@handle" member_.handle
              parameter "@chat" member_.chat_only
              parameter "@now" stamp ]

    let messageColumns =
        "seq, id, sender_kind, member_id, session_id, handle, content, created_at"

    let readMessage room (reader: SqliteDataReader) =
        { room_id = room
          seq = reader.GetInt64 0
          id = reader.GetString 1
          sender_kind = parse RoomActorKind.parse (reader.GetString 2)
          member_id = text reader 3
          session_id = text reader 4
          handle = reader.GetString 5
          content = reader.GetString 6
          created_at = reader.GetInt64 7 }

    let append tx room (kind: RoomActorKind) (sender: RoomMember option) handle content (client: ClientRequest option) =
        let stamp = now ()

        let message =
            query
                tx
                ("INSERT INTO room_messages(id, room_id, sender_kind, member_id, session_id, handle, content, created_at, post_id, post_digest)
                  VALUES (@id, @room, @kind, @member, @session, @handle, @content, @now, @post, @digest) RETURNING "
                 + messageColumns)
                [ roomId room
                  parameter "@id" (Guid.NewGuid().ToString("N"))
                  parameter "@kind" kind.key
                  optional "@member" (sender |> Option.map _.member_id)
                  optional "@session" (sender |> Option.map _.session_id)
                  parameter "@handle" handle
                  parameter "@content" content
                  parameter "@now" stamp
                  optional "@post" (client |> Option.map _.id)
                  optional "@digest" (client |> Option.map _.digest) ]
                (readMessage room)
            |> List.exactlyOne

        touch tx room stamp
        message

    let deliveryColumns =
        "input_id, room_id, member_id, session_id, batch_id, through_seq, relay_id, remaining"

    let readDelivery (reader: SqliteDataReader) =
        { inputId = reader.GetString 0
          roomId = reader.GetString 1
          memberId = reader.GetString 2
          sessionId = reader.GetString 3
          batchId = text reader 4
          state =
            if reader.IsDBNull 5 then
                RoomDeliveryState.Pending
            else
                RoomDeliveryState.Dispatched(reader.GetInt64 5)
          relayId = reader.GetString 6
          remaining = reader.GetInt32 7 }

    let cancel tx predicate parameters =
        query
            tx
            ("WITH affected AS MATERIALIZED (
                 SELECT rowid AS position, batch_id FROM room_deliveries WHERE "
             + predicate
             + ")
              DELETE FROM room_deliveries WHERE EXISTS (
                 SELECT 1 FROM affected a WHERE a.position = room_deliveries.rowid OR
                   (a.batch_id = room_deliveries.batch_id AND a.position < room_deliveries.rowid))
              RETURNING session_id, input_id;")
            parameters
            (fun reader -> reader.GetString 0, reader.GetString 1)

    let enqueue tx room (plan: RoomDeliveryPlan) =
        result {
            let sessions =
                query tx "SELECT session_id FROM room_deliveries;" [] (fun reader -> reader.GetString 0)

            do! check (sessions.Length + plan.members.Length <= 256) "The room delivery queue is full."

            let counts = sessions |> List.countBy id |> Map.ofList

            for member_ in plan.members do
                do! check (defaultArg (counts.TryFind member_.session_id) 0 < 32) "A member's delivery queue is full."

            let batch =
                if plan.serial then
                    Some(Guid.NewGuid().ToString("N"))
                else
                    None

            if not plan.members.IsEmpty then
                execute
                    tx
                    "UPDATE room_deliveries SET remaining = @remaining WHERE relay_id = @relay;"
                    [ parameter "@remaining" plan.relay.remaining
                      parameter "@relay" plan.relay.id ]

            for member_ in plan.members do
                execute
                    tx
                    """INSERT INTO room_deliveries(input_id, room_id, member_id, session_id, batch_id, relay_id, remaining)
                       VALUES (@id, @room, @member, @session, @batch, @relay, @remaining);"""
                    [ roomId room
                      parameter "@id" (Guid.NewGuid().ToString("N"))
                      parameter "@member" member_.member_id
                      parameter "@session" member_.session_id
                      optional "@batch" batch
                      parameter "@relay" plan.relay.id
                      parameter "@remaining" plan.relay.remaining ]
        }

    let clearStaged tx sessions =
        for session in sessions do
            execute tx "DELETE FROM staged_sessions WHERE session_id = @session;" [ parameter "@session" session ]

    let checkCapacity tx =
        let count =
            query tx "SELECT count(*) FROM rooms;" [] (fun reader -> reader.GetInt32 0)
            |> List.exactlyOne

        check (count < RoomLimits.maximumRooms) "At most 128 rooms can be retained."

    member _.Get room =
        transaction false (fun tx -> snapshot tx room)

    member _.List() =
        transaction false (fun tx ->
            query tx """SELECT id, title, mode, archived, updated_at, (
                       SELECT group_concat(handle, ',' ORDER BY rowid) FROM room_members WHERE room_id = rooms.id)
                   FROM rooms ORDER BY updated_at DESC, id;""" [] (fun reader ->
                { room_id = reader.GetString 0
                  title = reader.GetString 1
                  mode = parse RoomMode.parse (reader.GetString 2)
                  archived = reader.GetBoolean 3
                  updated_at = reader.GetInt64 4
                  handles =
                    text reader 5
                    |> Option.map (fun handles -> handles.Split(',') |> Array.toList)
                    |> Option.defaultValue [] }))

    member _.CheckCapacity() = transaction false checkCapacity

    member _.Stage sessions =
        transaction true (fun tx ->
            for session in sessions do
                execute
                    tx
                    "INSERT INTO staged_sessions(session_id) VALUES (@session);"
                    [ parameter "@session" session ])

    member _.StagedSessions() =
        transaction false (fun tx ->
            query tx "SELECT session_id FROM staged_sessions;" [] (fun reader -> reader.GetString 0))

    member _.ClearStaged sessions =
        transaction true (fun tx -> clearStaged tx sessions)

    member _.Create(room, title, mode: RoomMode, entries, staged) =
        transaction true (fun tx ->
            result {
                do! checkCapacity tx
                let stamp = now ()

                execute
                    tx
                    "INSERT INTO rooms(id, title, mode, created_at, updated_at) VALUES (@room, @title, @mode, @now, @now);"
                    [ roomId room
                      parameter "@title" title
                      parameter "@mode" mode.key
                      parameter "@now" stamp ]

                List.iter (insertMember tx room stamp) entries
                clearStaged tx staged
                return required tx room
            })

    member _.Edit(room, changes: RoomEdit, entries, staged) =
        transaction true (fun tx ->
            result {
                let! row = get tx room
                let ids = row.members |> List.map _.member_id |> Set.ofList

                do!
                    check
                        (changes.members |> List.forall (fun change -> ids.Contains change.memberId))
                        "Room member is unavailable."

                let stamp = now ()

                execute
                    tx
                    """UPDATE rooms SET title = coalesce(@title, title), mode = coalesce(@mode, mode),
                       archived = coalesce(@archived, archived), updated_at = @now WHERE id = @room;"""
                    [ roomId room
                      optional "@title" changes.title
                      optional "@mode" (changes.mode |> Option.map _.key)
                      optional "@archived" changes.archived
                      parameter "@now" stamp ]

                for change in changes.members do
                    let parameters = [ roomId room; parameter "@member" change.memberId ]

                    match change with
                    | RoomMemberEdit.Remove _ ->
                        execute tx "DELETE FROM room_members WHERE room_id = @room AND member_id = @member;" parameters
                    | RoomMemberEdit.SetMuted(_, muted) ->
                        execute
                            tx
                            "UPDATE room_members SET muted = @muted WHERE room_id = @room AND member_id = @member;"
                            (parameter "@muted" muted :: parameters)

                List.iter (insertMember tx room stamp) entries
                clearStaged tx staged
                return required tx room
            })

    member _.Delete room =
        transaction true (fun tx ->
            get tx room
            |> Result.map (fun _ -> execute tx "DELETE FROM rooms WHERE id = @room;" [ roomId room ]))

    member _.RemoveSession(session, deleteBinding) =
        transaction true (fun tx ->
            let rooms = affected tx session
            let parameters = [ parameter "@session" session ]
            let revoked = cancel tx "session_id = @session" parameters
            execute tx "DELETE FROM room_members WHERE session_id = @session;" parameters

            if deleteBinding then
                execute tx "DELETE FROM session_profiles WHERE session_id = @session;" parameters

            List.iter (fun room -> touch tx room (now ())) rooms
            rooms, revoked)

    member _.SessionRooms session =
        transaction false (fun tx -> affected tx session)

    member _.IsChatOnlyMember session =
        transaction false (fun tx ->
            query
                tx
                "SELECT 1 FROM room_members WHERE session_id = @session AND chat_only = 1 LIMIT 1;"
                [ parameter "@session" session ]
                ignore
            |> List.isEmpty
            |> not)

    member _.MemberSessions() =
        transaction false (fun tx ->
            query tx "SELECT DISTINCT session_id FROM room_members;" [] (fun reader -> reader.GetString 0))

    member _.FindPost(client: ClientRequest) =
        transaction false (fun tx ->
            query
                tx
                ("SELECT "
                 + messageColumns
                 + ", room_id, post_digest FROM room_messages WHERE post_id = @post;")
                [ parameter "@post" client.id ]
                (fun reader -> readMessage (reader.GetString 8) reader, reader.GetString 9)
            |> List.tryHead
            |> function
                | Some(message, digest) when digest = client.digest -> Ok(Some message)
                | Some _ -> Error "The request ID was already used for a different room post."
                | None -> Ok None)

    member _.Post(client, room, content, plan) =
        transaction true (fun tx ->
            enqueue tx room plan
            |> Result.map (fun () -> append tx room RoomActorKind.User None "You" content (Some client)))

    member _.Continue(room, plan) =
        transaction true (fun tx -> enqueue tx room plan)

    member _.Send(room, sender: RoomMember, content, plan, exhausted) =
        transaction true (fun tx ->
            result {
                if not exhausted then
                    do! enqueue tx room plan

                let message =
                    append tx room RoomActorKind.Agent (Some sender) sender.handle content None

                let notice =
                    if exhausted then
                        Some(
                            append
                                tx
                                room
                                RoomActorKind.System
                                None
                                "System"
                                "The room relay budget is exhausted."
                                None
                        )
                    else
                        None

                return message, notice
            })

    member _.Read(room, after: int64 option, seqs: int64 list, limit: int) =
        let predicate, parameters =
            match seqs with
            | [] -> "seq > @after", [ parameter "@after" (defaultArg after 0L) ]
            | _ -> "seq IN (SELECT value FROM json_each(@seqs))", [ parameter "@seqs" (HostJson.serialize seqs) ]

        transaction false (fun tx ->
            query
                tx
                ("SELECT "
                 + messageColumns
                 + " FROM room_messages WHERE room_id = @room AND "
                 + predicate
                 + " ORDER BY seq LIMIT @limit;")
                (roomId room :: parameter "@limit" limit :: parameters)
                (readMessage room))

    member _.Unread(room, memberId, limit) =
        transaction false (fun tx ->
            query
                tx
                ("SELECT "
                 + messageColumns
                 + " FROM room_messages
                       WHERE room_id = @room AND seq > (SELECT last_seen_seq FROM room_members WHERE member_id = @member)
                       ORDER BY seq DESC LIMIT @limit;")
                [ roomId room; parameter "@member" memberId; parameter "@limit" limit ]
                (readMessage room)
            |> List.rev)

    member _.LastSpeaker room =
        transaction false (fun tx ->
            query
                tx
                "SELECT member_id FROM room_messages WHERE room_id = @room AND sender_kind = 'agent' ORDER BY seq DESC LIMIT 1;"
                [ roomId room ]
                (fun reader -> reader.GetString 0)
            |> List.tryHead)

    member _.HasActiveDeliveries room =
        transaction false (fun tx ->
            query tx "SELECT 1 FROM room_deliveries WHERE room_id = @room LIMIT 1;" [ roomId room ] ignore
            |> List.isEmpty
            |> not)

    member _.ActiveDeliveries() =
        transaction false (fun tx ->
            query tx ("SELECT " + deliveryColumns + " FROM room_deliveries ORDER BY rowid;") [] readDelivery)

    member _.SetDispatch(input, through) =
        transaction true (fun tx ->
            execute
                tx
                "UPDATE room_deliveries SET through_seq = @through WHERE input_id = @input;"
                [ parameter "@input" input; optional "@through" (through: int64 option) ])

    member _.HasDelivery input =
        transaction false (fun tx ->
            query tx "SELECT 1 FROM room_deliveries WHERE input_id = @input;" [ parameter "@input" input ] ignore
            |> List.isEmpty
            |> not)

    member _.MarkAttached(memberId, through) =
        transaction true (fun tx ->
            execute
                tx
                "UPDATE room_members SET last_seen_seq = max(last_seen_seq, @through) WHERE member_id = @member;"
                [ parameter "@through" through; parameter "@member" memberId ])

    member _.Settle(delivery: RoomDelivery, outcome) =
        transaction true (fun tx ->
            let parameters = [ parameter "@input" delivery.inputId ]

            let remove () =
                if write tx "DELETE FROM room_deliveries WHERE input_id = @input;" parameters > 0 then
                    [ delivery.sessionId, delivery.inputId ]
                else
                    []

            match outcome with
            | RoomTurnOutcome.Replied(sender, content) ->
                let revoked = remove ()

                let message =
                    if revoked.IsEmpty then
                        None
                    else
                        Some(append tx delivery.roomId RoomActorKind.Agent (Some sender) sender.handle content None)

                message, revoked
            | RoomTurnOutcome.Posted -> None, remove ()
            | RoomTurnOutcome.Cancelled
            | RoomTurnOutcome.Interrupted ->
                let revoked = cancel tx "input_id = @input" parameters

                let notice =
                    match revoked, delivery.state, outcome with
                    | [], _, _ -> None
                    | _, _, RoomTurnOutcome.Interrupted ->
                        Some "An agent turn may have been interrupted before the host restarted."
                    | _, RoomDeliveryState.Dispatched _, _ when delivery.batchId.IsSome ->
                        Some "The room exchange stopped before the agent finished its turn."
                    | _ -> None

                let message =
                    notice
                    |> Option.map (fun text -> append tx delivery.roomId RoomActorKind.System None "System" text None)

                message, revoked)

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

    member _.RemoveProfile session =
        transaction true (fun tx ->
            execute tx "DELETE FROM session_profiles WHERE session_id = @session;" [ parameter "@session" session ])

    member _.BindProfile(session, binding: SessionProfile) =
        transaction true (fun tx ->
            execute
                tx
                "INSERT INTO session_profiles(session_id, profile, raw_prompt) VALUES (@session, @profile, @raw);"
                [ parameter "@session" session
                  optional "@profile" binding.name
                  parameter "@raw" binding.rawPrompt ])

    static member Open directory =
        new ChannelStore(ChannelDatabase.openStore directory)

    interface IDisposable with
        member _.Dispose() = lock gate connection.Dispose
