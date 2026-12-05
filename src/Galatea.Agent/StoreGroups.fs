namespace Galatea.Agent

open System
open System.Security.Cryptography
open System.Text
open StoreSql
open GroupRows

[<AutoOpen>]
module internal GroupStore =
    [<RequireQualifiedAccess>]
    type GroupPostChange =
        | Replay
        | Posted
        | RelayPaused of notice: GroupMessageRecord

    let private attachedWake tx receipt =
        wakes tx "input_id=@input AND attached_seq IS NOT NULL" [ input receipt ]
        |> List.tryHead

    let private completeTurn tx (wake: GroupWake) (posted: int64 option) mid text now =
        let post =
            if posted.IsNone && not (String.IsNullOrWhiteSpace text) then
                let m = members tx wake.groupId |> List.find (fun m -> m.sessionId = wake.sessionId)
                let (MessageId inputId) = wake.inputId

                Some(
                    append
                        tx
                        wake.groupId
                        "agent"
                        (Some m.sessionId)
                        m.handle
                        (HostGroups.finalText m.sessionId mid text)
                        (Some
                            {
                                id = "turn:" + inputId
                                digest = inputId
                            })
                        now
                )
            else
                None

        let seq =
            post
            |> Option.map _.seq
            |> Option.orElse posted
            |> Option.defaultValue wake.triggerSeq

        completeWake tx wake seq
        post

    let private editMember tx id now (notices: ResizeArray<GroupMessageRecord>) edit =
        let change sid sql args cancel =
            if cancel then
                notices.AddRange(cancelSession tx sid now)

            if
                execute tx (sql + " WHERE group_id=@group AND session_id=@session") ([ group id; session sid ] @ args) =
                    1
            then
                Ok()
            else
                Error "The Group member is unavailable."

        match edit with
        | GroupMemberEdit.Add(binding, handle, coordinator) ->
            match binding with
            | GroupMemberSession.Existing sid ->
                let available =
                    query
                        tx
                        """SELECT 1 FROM sessions WHERE id=@session AND closed=0 AND parent_id IS NULL
                                AND NOT EXISTS(SELECT 1 FROM messages WHERE session_id=@session AND queued=1)
                                AND NOT EXISTS(SELECT 1 FROM tasks WHERE session_id=@session AND done=0)
                                AND NOT EXISTS(SELECT 1 FROM group_members WHERE session_id=@session)"""
                        [ session sid ]
                        ignore

                if available.IsEmpty then
                    Error "Attaching a Session requires an idle, open standalone Root."
                else
                    add tx id sid handle coordinator now
            | GroupMemberSession.Create(sid, settings) ->
                StoreSessions.createSession tx settings None None now (Some sid) None None None false Set.empty
                |> Result.bind (fun _ -> add tx id sid handle coordinator now)
        | GroupMemberEdit.Remove sid -> change sid "DELETE FROM group_members" [] true
        | GroupMemberEdit.SetMuted(sid, muted) ->
            change sid "UPDATE group_members SET muted=@muted" [ "@muted", box muted ] muted
        | GroupMemberEdit.SetCoordinator sid ->
            execute tx "UPDATE group_members SET is_coordinator=0 WHERE group_id=@group" [ group id ]
            |> ignore

            change sid "UPDATE group_members SET is_coordinator=1" [] false

    let private apply tx id now notices edits =
        List.fold (fun state edit -> state |> Result.bind (fun () -> editMember tx id now notices edit)) (Ok()) edits

    let private openGroup tx id =
        match get tx id with
        | Some row when not row.archived -> Ok row
        | _ -> Error "The Group is unavailable or archived."

    let private available tx (row: GroupRecord) =
        query
            tx
            ("SELECT "
             + memberColumns
             + eligibleMembers
             + " AND m.group_id=@group ORDER BY m.position")
            [ group row.id ]
            memberRow

    let private normalize (s: string) =
        if String.IsNullOrWhiteSpace s then
            ""
        else
            s.Trim().TrimStart('@').ToLowerInvariant()

    let private resolve (members: GroupMemberRecord list) dispatch =
        match dispatch with
        | GroupDispatch.NoteOnly -> Ok([], GroupOrder.Parallel)
        | GroupDispatch.All order ->
            if members.IsEmpty then
                Error "No eligible group members to wake."
            else
                Ok(members, order)
        | GroupDispatch.Coordinator ->
            match List.tryFind (fun (m: GroupMemberRecord) -> m.isCoordinator) members with
            | None -> Error "The Group coordinator is unavailable."
            | Some m -> Ok([ m ], GroupOrder.Parallel)
        | GroupDispatch.Handles(handles, order) ->
            let byName = members |> List.map (fun m -> normalize m.handle, m) |> Map.ofList
            let found = handles |> List.choose (fun name -> Map.tryFind name byName)

            if found.Length <> handles.Length then
                Error "A named Group member is unavailable."
            else
                Ok(found, order)

    let private resetHops tx id =
        execute tx "UPDATE groups SET agent_hops=0 WHERE id=@group" [ group id ]
        |> ignore

    type WakeCandidate =
        {
            wake: GroupWake
            reader: Session
            members: GroupMemberRecord list
            trees: WorktreeRecord list
        }

    let private wakeCandidate tx sid =
        selectWakes tx ("session_id=@session AND " + eligible) [ session sid ] " LIMIT 1"
        |> List.tryHead
        |> Option.map (fun wake ->
            let reader = (StoreSessions.sessionIn tx sid).Value

            let trees =
                query
                    tx
                    (StoreWorktrees.select
                     + " WHERE state IN ('active','sealed') AND owner_session_id IN (SELECT session_id FROM group_members WHERE group_id=@group) ORDER BY id")
                    [ group wake.groupId ]
                    StoreWorktrees.read
                |> List.filter (fun tree ->
                    tree.ownerSession = Some sid
                    || (reader.settings.workspace <> Workspace.None
                        && not (Workspace.isBlindReview reader.settings.workspace)))

            {
                wake = wake
                reader = reader
                members = members tx wake.groupId
                trees = trees
            })

    type Store with
        member store.GroupOf(sid) =
            store.ReadTransaction(fun tx -> GroupRows.groupOf tx sid)

        member store.GroupMember(sid) =
            store.ReadTransaction(fun tx ->
                query
                    tx
                    ("SELECT " + memberColumns + eligibleMembers + " AND m.session_id=@session")
                    [ session sid ]
                    memberRow
                |> List.tryHead)

        member store.GetGroup(id: GroupId) : GroupRecord option =
            store.ReadTransaction(fun tx -> get tx id)

        member store.ListGroups() =
            store.ReadTransaction(fun tx ->
                query tx "SELECT id FROM groups ORDER BY updated_at DESC,id" [] (fun r -> GroupId(r.GetString 0))
                |> List.choose (get tx))

        member store.GroupSummariesFrom(cursor, needle, limit) : GroupSummaryRecord list * string option =
            store.ReadTransaction(fun tx ->
                (nonNull tx.Connection)
                    .CreateFunction(
                        "group_directory_contains",
                        Func<string, string, bool>(fun text query ->
                            text.Contains(query, StringComparison.OrdinalIgnoreCase))
                    )

                let rows =
                    query
                        tx
                        """WITH page AS MATERIALIZED (
                               SELECT id,title,archived,updated_at FROM groups
                               WHERE id > @start ORDER BY id LIMIT @limit
                           )
                           SELECT id,title,archived,updated_at,
                               CASE WHEN @query IS NULL
                                   OR group_directory_contains(page.id,@query)
                                   OR group_directory_contains(page.title,@query)
                                   OR EXISTS (SELECT 1 FROM group_members
                                              WHERE group_id=page.id AND group_directory_contains(handle,@query))
                               THEN (SELECT count(*) FROM group_members WHERE group_id=page.id) END
                           FROM page ORDER BY id"""
                        [
                            "@start", box (defaultArg cursor "")
                            "@limit", box limit
                            "@query", optional needle
                        ]
                        (fun r ->
                            let id = r.GetString 0

                            id,
                            (if r.IsDBNull 4 then
                                 None
                             else
                                 Some(
                                     {
                                         id = GroupId id
                                         title = r.GetString 1
                                         archived = r.GetBoolean 2
                                         updatedAt = ofUnix (r.GetInt64 3)
                                         memberCount = r.GetInt64 4
                                     }
                                     : GroupSummaryRecord
                                 )))

                let after =
                    if rows.Length = limit then
                        List.tryLast rows |> Option.map fst
                    else
                        None

                List.choose snd rows, after)

        member store.CreateGroup(id, title: string, entries, now) =
            store.WriteTransaction(fun tx ->
                let inserted =
                    execute
                        tx
                        "INSERT INTO groups(id,title,created_at,updated_at) VALUES(@group,@title,@now,@now) ON CONFLICT(id) DO NOTHING"
                        [ group id; "@title", box title; "@now", box (toUnix now) ]

                if inserted = 0 then
                    Error "A Group with that ID already exists."
                else
                    apply tx id now (ResizeArray()) entries
                    |> Result.map (fun () -> (get tx id).Value))

        member store.EditGroup(id, edit: GroupEdit, now) =
            store.WriteTransaction(fun tx ->
                let notices = ResizeArray()

                if edit.archived = Some true then
                    notices.AddRange(cancelWhere tx "group_id=@group" [ group id ] now)

                if edit.clearCoordinator then
                    execute tx "UPDATE group_members SET is_coordinator=0 WHERE group_id=@group" [ group id ]
                    |> ignore

                if
                    execute
                        tx
                        "UPDATE groups SET title=coalesce(@title,title),archived=coalesce(@archived,archived),updated_at=@now WHERE id=@group"
                        [
                            group id
                            "@title", optional edit.title
                            "@archived", optional edit.archived
                            "@now", box (toUnix now)
                        ]
                        =
                        0
                then
                    Error "The Group is unavailable."
                else
                    apply tx id now notices edit.members
                    |> Result.map (fun () -> (get tx id).Value, List.ofSeq notices))

        member store.DeleteGroup(id, now) =
            store.WriteTransaction(fun tx ->
                cancelWhere tx "group_id=@group" [ group id ] now |> ignore

                if execute tx "DELETE FROM groups WHERE id=@group" [ group id ] = 1 then
                    Ok()
                else
                    Error "The Group is unavailable.")

        member store.PostGroupMessage
            (id, sender: SessionId option, content, dispatch, now, ?postId: string, ?maxAutoHops: int)
            =
            store.WriteTransaction(fun tx ->
                let dispatch =
                    match dispatch with
                    | GroupDispatch.Handles(names, order) ->
                        GroupDispatch.Handles(names |> List.map normalize |> List.distinct, order)
                    | other -> other

                let client =
                    postId
                    |> Option.map (fun key ->
                        let digest =
                            StoreJson.groupPost id sender content dispatch
                            |> Encoding.UTF8.GetBytes
                            |> SHA256.HashData
                            |> Convert.ToHexString

                        {
                            id = "client:" + key
                            digest = digest
                        })

                let prior =
                    client
                    |> Option.bind (fun c ->
                        query
                            tx
                            ("SELECT " + columns + ",post_digest FROM group_messages WHERE post_id=@post")
                            [ "@post", box c.id ]
                            (fun r -> message r, r.GetString 8 = c.digest)
                        |> List.tryHead)

                match prior with
                | Some(row, true) -> Ok(row, GroupPostChange.Replay)
                | Some _ -> Error "The post ID was already used for another request."
                | None when
                    String.IsNullOrWhiteSpace content
                    || HostGroups.bytes content > HostGroups.postLimit
                    ->
                    Error "Group messages require 1 to 16384 bytes of text."
                | None ->
                    openGroup tx id
                    |> Result.bind (fun row ->
                        let members = available tx row

                        let actor =
                            match sender with
                            | None -> Ok("user", "You")
                            | Some sid ->
                                members
                                |> List.tryFind (fun m -> m.sessionId = sid)
                                |> Option.map (fun m -> "agent", m.handle)
                                |> function
                                    | Some v -> Ok v
                                    | None -> Error "The posting member is unavailable."

                        actor
                        |> Result.bind (fun (kind, handle) ->
                            resolve members dispatch
                            |> Result.map (fun (targets, order) ->
                                let post = append tx id kind sender handle content client now

                                let paused =
                                    match sender, targets with
                                    | None, _ ->
                                        resetHops tx id
                                        false
                                    | _, [] -> false
                                    | Some _, _ ->
                                        execute
                                            tx
                                            "UPDATE groups SET agent_hops=agent_hops+1 WHERE id=@group AND (@limit IS NULL OR agent_hops<@limit)"
                                            [ group id; "@limit", optional maxAutoHops ]
                                            =
                                            0

                                if paused then
                                    let text =
                                        $"Automatic Group relay paused after %d{maxAutoHops.Value} consecutive agent hops. Post a message or use Continue to resume."

                                    post,
                                    GroupPostChange.RelayPaused(append tx id "system" None "System" text None now)
                                else
                                    let chain = newId ()

                                    targets
                                    |> List.iteri (fun i target ->
                                        enqueue
                                            tx
                                            id
                                            post.seq
                                            now
                                            target
                                            (if order = GroupOrder.Serial then
                                                 GroupWakeKind.Serial(chain, int64 i + 1L)
                                             else
                                                 GroupWakeKind.Parallel))

                                    post, GroupPostChange.Posted))))

        member store.ContinueGroup(id, now) =
            store.WriteTransaction(fun tx ->
                openGroup tx id
                |> Result.bind (fun row ->
                    let candidates = available tx row

                    let last =
                        query
                            tx
                            "SELECT last_speaker_position FROM group_positions WHERE group_id=@group"
                            [ group id ]
                            (fun r -> integer r 0)
                        |> List.tryHead
                        |> Option.flatten
                        |> Option.defaultValue -1L

                    match
                        candidates
                        |> List.tryFind (fun m -> m.position > last)
                        |> Option.orElse (List.tryHead candidates)
                    with
                    | None -> Error "No eligible group members to wake."
                    | Some target ->
                        resetHops tx id

                        let trigger =
                            query
                                tx
                                "SELECT coalesce(max(seq),0) FROM group_messages WHERE group_id=@group"
                                [ group id ]
                                (fun r -> r.GetInt64 0)
                            |> List.exactlyOne

                        enqueue tx id trigger now target GroupWakeKind.Continue
                        Ok target.sessionId))

        member store.GroupHistory(id, after: int64, limit: int) =
            store.ReadTransaction(fun tx -> history tx id after (Math.Clamp(limit, 1, 1000)))

        member internal store.ReadGroupHistory(id, after, seqs: int64 list option, limit: int) =
            store.ReadTransaction(fun tx ->
                match seqs with
                | None -> history tx id after limit
                | Some seqs ->
                    query
                        tx
                        ("SELECT "
                         + columns
                         + " FROM group_messages WHERE group_id=@group AND seq>@after AND seq IN (SELECT value FROM json_each(@seqs)) ORDER BY seq LIMIT @limit")
                        [
                            group id
                            "@seqs", box (JsonOutput.items JsonOutput.number seqs |> JsonOutput.render)
                            "@after", box after
                            "@limit", box limit
                        ]
                        message)

        member store.ObserveGroup(id) =
            store.ReadTransaction(fun tx ->
                get tx id
                |> Option.map (fun row ->
                    let tasks =
                        StoreTasks.unfinishedTasksBySession tx (row.members |> List.map _.sessionId)

                    let sessions =
                        query
                            tx
                            ("SELECT "
                             + StoreSessions.sessionColumns
                             + " FROM sessions WHERE id IN (SELECT session_id FROM group_members WHERE group_id=@group)")
                            [ group id ]
                            (fun r ->
                                let memberSession = StoreSessions.readSession r
                                memberSession.id, (memberSession, defaultArg (tasks.TryFind memberSession.id) []))
                        |> Map.ofList

                    row, sessions, wakes tx "group_id=@group" [ group id ]))

        member store.GroupPendingWakes(id) =
            store.ReadTransaction(fun tx -> wakes tx "group_id=@group" [ group id ])

        member internal store.HasGroupWakes() =
            store.ReadTransaction(fun tx ->
                query tx "SELECT 1 FROM group_wakes LIMIT 1" [] ignore |> List.isEmpty |> not)

        member internal store.ReadyGroupSessions() =
            store.ReadTransaction(fun tx ->
                query tx ("SELECT DISTINCT session_id FROM group_wakes w WHERE " + eligible) [] (fun r ->
                    SessionId(r.GetString 0)))

        member internal store.GroupWakeCandidate(sid) =
            store.ReadTransaction(fun tx -> wakeCandidate tx sid)

        member internal store.ClaimGroupWake(candidate: WakeCandidate, readable: Set<string>, now) =
            let sid = candidate.reader.id

            store.WriteTransaction(fun tx ->
                match wakeCandidate tx sid with
                | Some actual when
                    actual.wake = candidate.wake
                    && actual.members = candidate.members
                    && actual.reader.settings.workspace = candidate.reader.settings.workspace
                    && not actual.reader.closed
                    && actual.trees = candidate.trees
                    ->
                    let wake = actual.wake
                    let current = actual.reader
                    let row = (get tx wake.groupId).Value
                    let recipient = row.members |> List.find (fun m -> m.sessionId = sid)

                    let trees =
                        actual.trees
                        |> List.filter (fun tree -> readable.Contains tree.id)
                        |> List.choose (fun tree -> tree.ownerSession |> Option.map (fun owner -> owner, tree.id))
                        |> Map.ofList

                    let unread = history tx row.id recipient.deliveredSeq 65

                    let messages =
                        if wake.kind <> GroupWakeKind.Continue && wake.triggerSeq <= recipient.deliveredSeq then
                            // Another wake may have advanced the cursor past an omitted trigger.
                            history tx row.id (wake.triggerSeq - 1L) 1 @ unread
                        else
                            unread

                    let text, first, through =
                        match HostGroups.timeline row recipient trees wake messages with
                        | HostGroups.Ready timeline -> timeline
                        | HostGroups.NeedsTriggerTail finish ->
                            query
                                tx
                                ("SELECT "
                                 + columns
                                 + " FROM group_messages WHERE group_id=@group AND seq>@after AND seq<=@trigger ORDER BY seq DESC LIMIT 64")
                                [
                                    group row.id
                                    "@after", box recipient.deliveredSeq
                                    "@trigger", box wake.triggerSeq
                                ]
                                message
                            |> finish

                    let body =
                        MessageBody.Input(Source.Peer(PeerOrigin.Group row.id), [ Part.Text text ])

                    let stored =
                        StoreMessages.insertMessageWithId true wake.inputId tx sid current.head 0L None None body now

                    StoreMessages.setHead tx sid stored.message true
                    let args = [ session sid; "@seq", box through ]

                    execute tx "UPDATE group_members SET delivered_seq=@seq WHERE session_id=@session" args
                    |> ignore

                    execute
                        tx
                        "UPDATE group_wakes SET attached_seq=@seq WHERE input_id=@input"
                        [ input wake.inputId; "@seq", box through ]
                    |> ignore

                    execute
                        tx
                        "DELETE FROM group_wakes WHERE session_id=@session AND kind='parallel' AND attached_seq IS NULL AND trigger_seq BETWEEN @first AND @seq"
                        (("@first", box first) :: args)
                    |> ignore

                    Ok(Some({ wake with attachedSeq = Some through }, stored))
                | _ -> Ok None)
            |> Result.defaultWith invalidOp

        member internal store.GroupWakeHandle(receipt) =
            store.ReadTransaction(fun tx ->
                query
                    tx
                    """SELECT m.handle FROM group_wakes w JOIN group_members m ON m.session_id=w.session_id
                            WHERE w.input_id=@input AND w.attached_seq IS NOT NULL"""
                    [ input receipt ]
                    (fun r -> r.GetString 0)
                |> List.tryHead)

        member internal store.OwnsGroupWake(receipt) =
            store.ReadTransaction(fun tx ->
                query
                    tx
                    "SELECT 1 FROM group_wakes WHERE input_id=@input AND attached_seq IS NOT NULL"
                    [ input receipt ]
                    ignore
                |> List.isEmpty
                |> not)

        member internal store.AppendGroupReply(session, receipt, posted, turn, now) =
            let text = Part.text turn.parts

            store.WriteTransaction(fun tx ->
                let current = StoreSessions.sessionIn tx session |> Option.get

                let assistant =
                    StoreMessages.appendAfter tx session current.head [ MessageBody.Assistant turn, None, now ]
                    |> List.exactlyOne

                let post =
                    attachedWake tx receipt
                    |> Option.bind (fun wake -> completeTurn tx wake posted assistant.message.id text now)

                Ok(assistant, post))
            |> Result.defaultWith invalidOp

        member internal store.CancelGroupWake(receipt, now) =
            store.WriteTransaction(fun tx ->
                attachedWake tx receipt
                |> Option.bind (fun wake -> cancel tx wake false now)
                |> Ok)
            |> Result.defaultWith invalidOp

        member internal store.RecoverGroupWakes(now) =
            store.WriteTransaction(fun tx ->
                for w in wakes tx "attached_seq IS NOT NULL" [] do
                    cancel tx w true now |> ignore

                cancelWhere
                    tx
                    """NOT EXISTS(SELECT 1 FROM group_members m JOIN groups g ON g.id=m.group_id JOIN sessions s ON s.id=m.session_id
                                  WHERE m.session_id=w.session_id AND m.group_id=w.group_id AND m.muted=0 AND g.archived=0 AND s.closed=0)"""
                    []
                    now
                |> ignore

                Ok())
            |> Result.defaultWith invalidOp
