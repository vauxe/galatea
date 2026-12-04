namespace Galatea.Agent

open System
open Microsoft.Data.Sqlite
open StoreSql

module internal GroupRows =
    let group (GroupId id) = "@group", box id
    let session (SessionId id) = "@session", box id
    let input (MessageId id) = "@input", box id

    let groupOf tx sid =
        query tx "SELECT group_id FROM group_members WHERE session_id=@session" [ session sid ] (fun r ->
            GroupId(r.GetString 0))
        |> List.tryHead

    let memberColumns =
        "m.group_id,m.session_id,m.handle,m.position,m.is_coordinator,m.muted,m.delivered_seq,m.joined_at"

    let memberRow (r: SqliteDataReader) : GroupMemberRecord =
        {
            groupId = GroupId(r.GetString 0)
            sessionId = SessionId(r.GetString 1)
            handle = r.GetString 2
            position = r.GetInt64 3
            isCoordinator = r.GetBoolean 4
            muted = r.GetBoolean 5
            deliveredSeq = r.GetInt64 6
            joinedAt = ofUnix (r.GetInt64 7)
        }

    let members tx id =
        query
            tx
            ("SELECT "
             + memberColumns
             + " FROM group_members m WHERE m.group_id=@group ORDER BY m.position")
            [ group id ]
            memberRow

    let eligibleMembers =
        " FROM group_members m JOIN groups g ON g.id=m.group_id JOIN sessions s ON s.id=m.session_id WHERE m.muted=0 AND g.archived=0 AND s.closed=0"

    let get tx id : GroupRecord option =
        query
            tx
            "SELECT title,archived,created_at,updated_at,(SELECT coalesce(max(seq),0) FROM group_messages WHERE group_id=@group) FROM groups WHERE id=@group"
            [ group id ]
            (fun r -> r.GetString 0, r.GetBoolean 1, ofUnix (r.GetInt64 2), ofUnix (r.GetInt64 3), r.GetInt64 4)
        |> List.tryHead
        |> Option.map (fun (title, archived, created, updated, latest) ->
            {
                GroupRecord.id = id
                title = title
                archived = archived
                createdAt = created
                updatedAt = updated
                latestSeq = latest
                members = members tx id
            })

    let add tx id sid (handle: string) coordinator now =
        if not (Galatea.GroupHandle.isValid handle) then
            Error "A Group handle must be a 1–64 character ASCII identifier and cannot be all."
        else
            // Retain the high-water mark even when the last member leaves.
            let position =
                query
                    tx
                    """INSERT INTO group_positions(group_id,last_position) VALUES(@group,0)
                                       ON CONFLICT(group_id) DO UPDATE SET last_position=last_position+1 RETURNING last_position"""
                    [ group id ]
                    (fun r -> r.GetInt64 0)
                |> List.exactlyOne

            let added =
                execute
                    tx
                    """INSERT INTO group_members(group_id,session_id,handle,position,is_coordinator,joined_at)
                          SELECT @group,id,@handle,@position,@coordinator,@now FROM sessions WHERE id=@session AND parent_id IS NULL
                          ON CONFLICT(group_id,handle) DO NOTHING
                          ON CONFLICT(group_id) WHERE is_coordinator=1 DO NOTHING"""
                    [
                        group id
                        session sid
                        "@position", box position
                        "@handle", box handle
                        "@coordinator", box coordinator
                        "@now", box (toUnix now)
                    ]

            if added = 1 then
                Ok()
            else
                Error "The Group needs an available Root Session, a unique handle and at most one coordinator."

    let columns = "id,seq,group_id,sender_kind,session_id,handle,content,created_at"

    let message (r: SqliteDataReader) : GroupMessageRecord =
        {
            GroupMessageRecord.id = r.GetString 0
            seq = r.GetInt64 1
            groupId = GroupId(r.GetString 2)
            senderKind =
                match r.GetString 3 with
                | "agent" -> GroupActorKind.Agent
                | "user" -> GroupActorKind.User
                | _ -> GroupActorKind.System
            sessionId = text r 4 |> Option.map SessionId
            handle = r.GetString 5
            content = r.GetString 6
            createdAt = ofUnix (r.GetInt64 7)
        }

    let append tx id kind sid handle content (client: ClientRequest option) now =
        let record =
            query
                tx
                ("INSERT INTO group_messages(id,group_id,sender_kind,session_id,handle,content,created_at,post_id,post_digest) VALUES(@id,@group,@kind,@sid,@handle,@content,@now,@post,@digest) RETURNING "
                 + columns)
                [
                    group id
                    "@id", box (newId ())
                    "@kind", box kind
                    "@sid", optional (sid |> Option.map (fun (SessionId s) -> s))
                    "@handle", box handle
                    "@content", box content
                    "@now", box (toUnix now)
                    "@post", optional (Option.map (fun (c: ClientRequest) -> c.id) client)
                    "@digest", optional (Option.map _.digest client)
                ]
                message
            |> List.exactlyOne

        execute tx "UPDATE groups SET updated_at=@now WHERE id=@group" [ group id; "@now", box (toUnix now) ]
        |> ignore

        sid
        |> Option.iter (fun speaker ->
            execute
                tx
                """UPDATE group_positions SET last_speaker_position=(SELECT position FROM group_members WHERE session_id=@session)
                          WHERE group_id=@group"""
                [ group id; session speaker ]
            |> ignore)

        record

    let history tx id after limit =
        query
            tx
            ("SELECT "
             + columns
             + " FROM group_messages WHERE group_id=@group AND seq>@after ORDER BY seq LIMIT @limit")
            [ group id; "@after", box after; "@limit", box limit ]
            message

    let selectWakes tx predicate args limit : GroupWake list =
        query
            tx
            ("SELECT input_id,group_id,session_id,kind,chain_id,step_no,trigger_seq,attached_seq FROM group_wakes w WHERE "
             + predicate
             + " ORDER BY created_at,trigger_seq,step_no,input_id"
             + limit)
            args
            (fun r ->
                {
                    GroupWake.inputId = MessageId(r.GetString 0)
                    groupId = GroupId(r.GetString 1)
                    sessionId = SessionId(r.GetString 2)
                    kind =
                        match r.GetString 3 with
                        | "serial" -> GroupWakeKind.Serial(r.GetString 4, r.GetInt64 5)
                        | "continue" -> GroupWakeKind.Continue
                        | _ -> GroupWakeKind.Parallel
                    triggerSeq = r.GetInt64 6
                    attachedSeq = integer r 7
                })

    let wakes tx predicate args = selectWakes tx predicate args ""

    let completeWake tx (wake: GroupWake) seq =
        let deleted =
            execute
                tx
                "DELETE FROM group_wakes WHERE input_id=@input AND attached_seq IS NOT NULL"
                [ input wake.inputId ]

        match wake.kind with
        | GroupWakeKind.Serial(chain, step) when deleted = 1 ->
            execute
                tx
                "UPDATE group_wakes SET trigger_seq=@seq WHERE chain_id=@chain AND step_no=@step"
                [ "@seq", box seq; "@step", box (step + 1L); "@chain", box chain ]
            |> ignore
        | _ -> ()

    let eligible =
        """attached_seq IS NULL
        AND NOT EXISTS(SELECT 1 FROM group_wakes active WHERE active.session_id=w.session_id AND active.attached_seq IS NOT NULL)
        AND NOT EXISTS
        (SELECT 1 FROM group_wakes earlier WHERE earlier.chain_id=w.chain_id AND earlier.step_no<w.step_no)"""

    let cancel tx (wake: GroupWake) recovery now =
        let (MessageId receipt) = wake.inputId

        let removed =
            match wake.kind with
            | GroupWakeKind.Serial(chain, step) ->
                execute
                    tx
                    "DELETE FROM group_wakes WHERE chain_id=@chain AND step_no>=@step"
                    [ "@chain", box chain; "@step", box step ]
            | _ -> execute tx "DELETE FROM group_wakes WHERE input_id=@input" [ input wake.inputId ]

        if
            removed > 0
            && (recovery
                || (match wake.kind with
                    | GroupWakeKind.Serial _ -> true
                    | _ -> false))
        then
            let key, notice =
                if recovery then
                    "recover:" + receipt, "An agent turn may have been interrupted before the host restarted."
                else
                    match wake.kind with
                    | GroupWakeKind.Serial(chain, _) -> "cancel:" + chain, "The serial Group conversation was stopped."
                    | _ -> invalidOp "A stopped chain requires a serial wake."

            let canPost =
                query
                    tx
                    """SELECT 1 FROM groups WHERE id=@group AND NOT EXISTS(SELECT 1 FROM group_messages WHERE post_id=@post)"""
                    [ group wake.groupId; "@post", box key ]
                    ignore

            if canPost.IsEmpty then
                None
            else
                Some(append tx wake.groupId "system" None "System" notice (Some { id = key; digest = notice }) now)
        else
            None

    let cancelWhere tx predicate args now =
        wakes tx predicate args |> List.choose (fun w -> cancel tx w false now)

    let cancelSession tx sid now =
        cancelWhere tx "session_id=@session" [ session sid ] now

    let enqueue tx id trigger now (target: GroupMemberRecord) kind =
        let name, chain, step =
            match kind with
            | GroupWakeKind.Serial(chain, step) -> "serial", Some chain, Some step
            | GroupWakeKind.Parallel -> "parallel", None, None
            | GroupWakeKind.Continue -> "continue", None, None

        execute
            tx
            """INSERT INTO group_wakes(input_id,group_id,session_id,kind,chain_id,step_no,trigger_seq,created_at)
                      VALUES(@input,@group,@session,@kind,@chain,@step,@seq,@now)"""
            [
                group id
                session target.sessionId
                "@input", box (newId ())
                "@kind", box name
                "@chain", optional chain
                "@step", optional step
                "@seq", box trigger
                "@now", box (toUnix now)
            ]
        |> ignore
