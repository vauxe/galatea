namespace Galatea.Agent

open Galatea.Core
open System
open System.Security.Cryptography
open System.Text
open StoreSql
open GroupRows

/// Pure Group post bounds and timeline text for wake delivery.
module internal GroupTimeline =
    let normalizeHandle (value: string) =
        if String.IsNullOrWhiteSpace value then
            ""
        else
            value.Trim().TrimStart('@').ToLowerInvariant()

    let bytes (s: string) = Encoding.UTF8.GetByteCount s

    let bounded maxBytes (text: string) =
        if bytes text <= maxBytes then
            text
        else
            text.Substring(0, TextBoundary.utf8PrefixLength (int64 maxBytes) text)

    let finalText (SessionId sid) (MessageId mid) text =
        if bytes text <= Galatea.Core.ContentLimits.maximumGroupContentBytes then
            text
        else
            let suffix = $"\n[Full reply in Session %s{sid}, message %s{mid}.]"

            bounded (Galatea.Core.ContentLimits.maximumGroupContentBytes - bytes suffix) text
            + suffix

    [<NoEquality; NoComparison>]
    type Timeline =
        | Ready of (string * int64)
        | NeedsTriggerTail of (GroupMessageRecord list -> string * int64)

    let private line (m: GroupMessageRecord) =
        let handle = bounded 4096 m.handle
        $"[#%d{m.seq}] @%s{handle}: %s{m.content}"

    let rec private fit limit footer (lines: string list) used count through remaining =
        match remaining with
        | [] -> String.concat "\n" (List.rev lines), through
        | (m: GroupMessageRecord) :: rest ->
            let line = line m
            let size = used + (if lines.IsEmpty then 0 else 1) + bytes line

            let next = max through m.seq

            if
                count < limit
                && size + (if rest.IsEmpty then 0 else bytes (footer next)) <= 65536
            then
                fit limit footer (line :: lines) size (count + 1) next rest
            else
                String.concat "\n" (List.rev lines) + footer through, through


    let readPage limit messages =
        let cursor through = $"\n[next_after=%d{through}]"
        fit limit cursor [] 0 0 0L messages |> fst

    let timeline
        (group: GroupRecord)
        (recipient: GroupMemberRecord)
        peerTrees
        (wake: GroupWake)
        (messages: GroupMessageRecord list)
        =
        let roster =
            group.members
            |> List.map (fun m ->
                let role = if m.isCoordinator then " (coordinator)" else ""

                let tree =
                    Map.tryFind m.sessionId peerTrees
                    |> Option.map (fun t -> $" (worktree %s{t})")
                    |> Option.defaultValue ""

                "@" + m.handle + role + tree)
            |> String.concat ", "

        let header = $"[Group: %s{group.title} | You: @%s{recipient.handle} | Members: "

        let footer seq =
            $"\n[More unread messages after #%d{seq}; use group_read to inspect.]"

        // Even an oversized roster must leave room for the first complete unread message.
        let reserved =
            match messages with
            | first :: rest ->
                1
                + bytes (line first)
                + (if rest.IsEmpty then
                       0
                   else
                       bytes (footer (max first.seq recipient.deliveredSeq)))
            | [] -> 64

        let fullHeader = header + roster + "]"

        let fitHeader reserved =
            if bytes fullHeader <= 65536 - reserved then
                fullHeader
            else
                bounded (65536 - reserved - bytes "…]") fullHeader + "…]"

        let header = fitHeader reserved

        match messages, wake.kind with
        | [], GroupWakeKind.Continue -> Ready(header + "\nContinue the conversation.", recipient.deliveredSeq)
        | _ ->
            let prefix, through =
                fit 64 footer [ header ] (bytes header) 0 recipient.deliveredSeq messages

            if through >= wake.triggerSeq then
                Ready(prefix, through)
            else
                let omission first =
                    $"[Unread messages #%d{recipient.deliveredSeq + 1L}..#%d{first - 1L} omitted; use group_read(after=%d{recipient.deliveredSeq}) to inspect.]"

                let trailing =
                    if group.latestSeq > wake.triggerSeq then
                        footer wake.triggerSeq
                    else
                        ""

                NeedsTriggerTail(fun tail ->
                    let trigger = List.head tail

                    let reserved =
                        bytes (omission trigger.seq) + bytes (line trigger) + bytes trailing + 2

                    let header = fitHeader reserved

                    let rec prepend used first lines remaining =
                        match remaining with
                        | m :: rest ->
                            let entry = line m
                            let size = used + 1 + bytes entry

                            if size + bytes (omission m.seq) <= 65536 then
                                prepend size m.seq (entry :: lines) rest
                            else
                                first, lines
                        | [] -> first, lines

                    let first, lines = prepend (bytes header + 1 + bytes trailing) trigger.seq [] tail
                    String.concat "\n" (header :: omission first :: lines) + trailing, trigger.seq)

[<AutoOpen>]
module internal GroupStore =
    [<RequireQualifiedAccess>]
    type GroupPostChange =
        | Replay
        | Posted of destinations: SessionId list
        | RelayPaused of notice: GroupMessageRecord

    [<RequireQualifiedAccess; NoEquality; NoComparison>]
    type BatchReply =
        | Answered of TaskReply
        | Inline of TaskId * Outcome
        | Post of task: TaskId * message: string * handles: string list * wait: bool

    /// Only addressed human dispatches reset the automatic relay.
    [<RequireQualifiedAccess>]
    type private GroupPoster =
        | User of postId: string option
        | Agent of SessionId * input: MessageId * maxAutoHops: int

    let private attachedWake tx receipt =
        wakes tx "input_id=@input AND attached_seq IS NOT NULL" [ input receipt ]
        |> List.tryHead

    let private completeTurn tx (wake: GroupWake) posted mid text now =
        let post =
            if not posted && not (String.IsNullOrWhiteSpace text) then
                let m = members tx wake.groupId |> List.find (fun m -> m.sessionId = wake.sessionId)
                let (MessageId inputId) = wake.inputId

                Some(
                    append
                        tx
                        wake.groupId
                        "agent"
                        (Some m.sessionId)
                        m.handle
                        (GroupTimeline.finalText m.sessionId mid text)
                        (Some
                            {
                                id = "turn:" + inputId
                                nonInteractive = false
                                digest = inputId
                            })
                        now
                )
            else
                None

        completeWake tx wake.inputId
        post

    let private editMember tx id now edit =
        let change sid sql args cancel =
            if cancel then
                cancelWhere tx "session_id=@session" [ session sid ]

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
                    hasRow
                        tx
                        """SELECT 1 FROM sessions WHERE id=@session AND closed=0 AND parent_id IS NULL
                                AND NOT EXISTS(SELECT 1 FROM messages WHERE session_id=@session AND (queued=1 OR run_state IN ('active','private')))
                                AND NOT EXISTS(SELECT 1 FROM tasks WHERE session_id=@session AND done=0)
                                AND NOT EXISTS(SELECT 1 FROM group_members WHERE session_id=@session)"""
                        [ session sid ]

                if available then
                    add tx id sid handle coordinator now
                else
                    Error "Attaching a Session requires an idle, open standalone Root."
            | GroupMemberSession.Create(sid, settings) ->
                StoreSessions.createSession
                    tx
                    settings
                    (SessionLineage.Root None)
                    None
                    now
                    (Some sid)
                    None
                    false
                    Set.empty
                |> Result.bind (fun _ -> add tx id sid handle coordinator now)
        | GroupMemberEdit.Remove sid -> change sid "DELETE FROM group_members" [] true
        | GroupMemberEdit.SetMuted(sid, muted) ->
            change sid "UPDATE group_members SET muted=@muted" [ "@muted", box muted ] muted
        | GroupMemberEdit.SetCoordinator sid ->
            execute tx "UPDATE group_members SET is_coordinator=0 WHERE group_id=@group" [ group id ]
            |> ignore

            change sid "UPDATE group_members SET is_coordinator=1" [] false

    let private apply tx id now edits =
        List.fold (fun state edit -> state |> Result.bind (fun () -> editMember tx id now edit)) (Ok()) edits

    let private openGroupLatestSeq tx id =
        query
            tx
            """SELECT (SELECT coalesce(max(seq),0) FROM group_messages WHERE group_id=@group)
               FROM groups WHERE id=@group AND archived=0"""
            [ group id ]
            (fun r -> r.GetInt64 0)
        |> List.tryHead
        |> function
            | Some seq -> Ok seq
            | None -> Error "The Group is unavailable or archived."

    let private available tx id =
        query
            tx
            ("SELECT "
             + memberColumns
             + eligibleMembers
             + " AND m.group_id=@group ORDER BY m.position")
            [ group id ]
            memberRow

    let private resolve (members: GroupMemberRecord list) dispatch =
        match dispatch with
        | GroupDispatch.NoteOnly -> Ok []
        | GroupDispatch.All ->
            if members.IsEmpty then
                Error "No eligible group members to wake."
            else
                Ok members
        | GroupDispatch.Coordinator ->
            match List.tryFind (fun (m: GroupMemberRecord) -> m.isCoordinator) members with
            | None -> Error "The Group coordinator is unavailable."
            | Some m -> Ok [ m ]
        | GroupDispatch.Handles handles ->
            let byName =
                members
                |> List.map (fun m -> GroupTimeline.normalizeHandle m.handle, m)
                |> Map.ofList

            let found = handles |> List.choose (fun name -> Map.tryFind name byName)

            if found.Length <> handles.Length then
                Error "A named Group member is unavailable."
            else
                Ok found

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
                // The query selects owners from the wake's Group, and Group members are Roots.
                |> List.filter (fun tree ->
                    (WorktreeRelation.visible reader tree.ownerSession (fun _ -> false) (fun _ -> true)).IsSome)

            {
                wake = wake
                reader = reader
                members = members tx wake.groupId
                trees = trees
            })

    let private postIn tx id (poster: GroupPoster) (content: string) dispatch now =
        let sender, postId =
            match poster with
            | GroupPoster.User key -> None, key
            | GroupPoster.Agent(sid, _, _) -> Some sid, None

        let dispatch =
            match dispatch with
            | GroupDispatch.Handles names ->
                GroupDispatch.Handles(names |> List.map GroupTimeline.normalizeHandle |> List.distinct |> List.sort)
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
                    nonInteractive = false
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
            || GroupTimeline.bytes content > Galatea.Core.ContentLimits.maximumGroupContentBytes
            ->
            Error "Group messages require 1 to 16384 bytes of text."
        | None ->
            openGroupLatestSeq tx id
            |> Result.bind (fun _ ->
                let members = available tx id

                let actor =
                    match poster with
                    | GroupPoster.User _ -> Ok("user", "You")
                    | GroupPoster.Agent(sid, receipt, _) ->
                        attachedWake tx receipt
                        |> Option.filter (fun w -> w.groupId = id && w.sessionId = sid)
                        |> Option.bind (fun _ -> members |> List.tryFind (fun m -> m.sessionId = sid))
                        |> Option.map (fun m -> "agent", m.handle)
                        |> function
                            | Some v -> Ok v
                            | None -> Error "The posting member is unavailable."

                actor
                |> Result.bind (fun (kind, handle) ->
                    resolve members dispatch
                    |> Result.bind (fun targets ->
                        let destinations = targets |> List.map _.sessionId

                        StoreRuns.capacity tx destinations
                        |> Result.map (fun () -> targets, destinations))
                    |> Result.map (fun (targets, destinations) ->
                        let post = append tx id kind sender handle content client now

                        let pausedAt =
                            match poster, targets with
                            | _, [] -> None
                            | GroupPoster.User _, _ ->
                                resetHops tx id
                                None
                            | GroupPoster.Agent(_, _, limit), _ ->
                                if
                                    execute
                                        tx
                                        "UPDATE groups SET agent_hops=agent_hops+1 WHERE id=@group AND agent_hops<@limit"
                                        [ group id; "@limit", box limit ]
                                        =
                                        0
                                then
                                    Some limit
                                else
                                    None

                        match pausedAt with
                        | Some limit ->
                            let text =
                                $"Automatic Group relay paused after %d{limit} consecutive agent hops. Dispatch to a member or use Continue to resume."

                            post, GroupPostChange.RelayPaused(append tx id "system" None "System" text None now)
                        | None ->
                            for target in targets do
                                enqueue tx id post.seq now target GroupWakeKind.Parallel

                            post, GroupPostChange.Posted destinations)))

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

        member store.GroupSummariesFrom(cursor, needle, limit) : GroupSummaryRecord list * string option =
            store.ReadTransaction(fun tx ->
                let rows =
                    query
                        tx
                        """WITH page AS MATERIALIZED (
                               SELECT id,title,archived,updated_at FROM groups
                               WHERE id > @start ORDER BY id LIMIT @limit
                           )
                           SELECT id,title,archived,updated_at,
                               CASE WHEN @query IS NULL
                                   OR listing_contains(page.id,@query)
                                   OR listing_contains(page.title,@query)
                                   OR EXISTS (SELECT 1 FROM group_members
                                              WHERE group_id=page.id AND listing_contains(handle,@query))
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
                    apply tx id now entries |> Result.map (fun () -> (get tx id).Value))

        member store.EditGroup(id, edit: GroupEdit, now) =
            store.WriteTransaction(fun tx ->
                if edit.archived = Some true then
                    cancelWhere tx "group_id=@group" [ group id ]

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
                    apply tx id now edit.members |> Result.map (fun () -> (get tx id).Value))

        member store.DeleteGroup(id) =
            store.WriteTransaction(fun tx ->
                if execute tx "DELETE FROM groups WHERE id=@group" [ group id ] = 1 then
                    Ok()
                else
                    Error "The Group is unavailable.")

        member store.PostGroupMessage(id, content, dispatch, now, ?postId: string) =
            store.WriteTransaction(fun tx -> postIn tx id (GroupPoster.User postId) content dispatch now)

        // Nothing outside the writer can observe a post without the result that authorized it.
        member internal store.CommitToolBatch
            (
                session,
                replies: (string * BatchReply) list,
                now,
                notice: string option,
                privateYield,
                wake: GroupWake option,
                maxHops
            ) =
            store.Write(fun tx ->
                let current = StoreSessions.sessionIn tx session |> Option.get
                let completed = ResizeArray<TaskId * Outcome>()
                let posts = ResizeArray<GroupMessageRecord * GroupPostChange>()
                let mutable postedAndYielded = false

                let finish task run =
                    match StoreTasks.taskStateIn tx task with
                    | None -> TaskReply.Finished Outcome.Cancelled
                    | Some(TaskState.Done prior) -> TaskReply.Finished prior
                    | Some(TaskState.Active state) ->
                        let outcome =
                            match state with
                            | ActiveTaskState.Pending
                            | ActiveTaskState.Approved when notice.IsNone -> run ()
                            | ActiveTaskState.Pending
                            | ActiveTaskState.Approved
                            | ActiveTaskState.WaitingForPermission _
                            | ActiveTaskState.WaitingForAnswer
                            | ActiveTaskState.Running -> Outcome.Cancelled

                        let summary =
                            match outcome with
                            | Outcome.Returned [ Part.TodoList items ] ->
                                Outcome.Returned [ Part.Text(TodoList.confirmation items) ]
                            | _ -> outcome

                        StoreTasks.setTaskState tx task (TaskState.Done summary) now
                        completed.Add(task, outcome)
                        TaskReply.Finished outcome

                let resolve =
                    function
                    | BatchReply.Answered reply -> reply
                    | BatchReply.Inline(task, outcome) -> finish task (fun () -> outcome)
                    | BatchReply.Post(task, message, handles, wait) ->
                        finish task (fun () ->
                            match wake with
                            | Some active when active.sessionId = session ->
                                let actor = GroupPoster.Agent(session, active.inputId, maxHops)

                                match postIn tx active.groupId actor message (GroupDispatch.Handles handles) now with
                                | Error reason -> Outcome.Failed reason
                                | Ok(post, change) ->
                                    posts.Add(post, change)
                                    postedAndYielded <- postedAndYielded || wait
                                    Outcome.Returned [ Part.Text $"Posted [#%d{post.seq}]." ]
                            | _ -> Outcome.Failed "Only the active Group turn can publish a post.")

                let results = replies |> List.map (fun (call, reply) -> call, resolve reply)

                let succeeded =
                    function
                    | _, TaskReply.Finished(Outcome.Returned _) -> true
                    | _ -> false

                let yielded =
                    notice.IsNone
                    && (postedAndYielded || (privateYield && List.forall succeeded results))

                if yielded then
                    wake |> Option.iter (fun active -> completeWake tx active.inputId)

                let bodies =
                    [
                        for call, reply in results do
                            MessageBody.Result(call, reply), None, now
                        for reason in Option.toList notice do
                            MessageBody.Notice reason, None, now
                    ]

                let messages = StoreMessages.appendAfter tx session current.head bodies
                messages, List.ofSeq completed, List.ofSeq posts, yielded)

        member store.ContinueGroup(id, now) =
            store.WriteTransaction(fun tx ->
                openGroupLatestSeq tx id
                |> Result.bind (fun trigger ->
                    let candidates = available tx id

                    let last =
                        query
                            tx
                            "SELECT last_speaker_position FROM group_positions WHERE group_id=@group"
                            [ group id ]
                            (fun r -> integer r 0)
                        |> List.tryHead
                        |> Option.flatten
                        |> Option.defaultValue -1L

                    let held =
                        selectWakes tx "group_id=@group AND held=1" [ group id ] " LIMIT 1"
                        |> List.tryHead

                    match
                        held,
                        candidates
                        |> List.tryFind (fun m -> m.position > last)
                        |> Option.orElse (List.tryHead candidates)
                    with
                    | Some wake, _ ->
                        match StoreRuns.executionBlocker tx wake.sessionId with
                        | Some reason -> Error reason
                        | None ->
                            resetHops tx id

                            execute tx "UPDATE group_wakes SET held=0 WHERE input_id=@input" [ input wake.inputId ]
                            |> ignore

                            Ok wake.sessionId
                    | None, None -> Error "No eligible group members to wake."
                    | None, Some target ->
                        StoreRuns.capacity tx [ target.sessionId ]
                        |> Result.map (fun () ->
                            resetHops tx id
                            enqueue tx id trigger now target GroupWakeKind.Continue
                            target.sessionId)))

        /// Posts after a sequence, optionally only the listed sequences, in order and at most 1000.
        member store.GroupHistory(id, after: int64, limit: int, ?seqs: int64 list) =
            let limit = Math.Clamp(limit, 1, 1000)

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
                hasRow
                    tx
                    ("SELECT 1 FROM group_wakes w WHERE attached_seq IS NOT NULL OR ("
                     + eligible
                     + ") LIMIT 1")
                    [])

        member internal store.HoldGroupWake(receipt) =
            store.Write(fun tx ->
                execute
                    tx
                    "UPDATE group_wakes SET held=1 WHERE input_id=@input AND attached_seq IS NULL"
                    [ input receipt ]
                |> ignore)

        member internal store.HasReadyGroupWake(sid) =
            store.ReadTransaction(fun tx ->
                hasRow
                    tx
                    ("SELECT 1 FROM group_wakes w WHERE session_id=@session AND "
                     + eligible
                     + " LIMIT 1")
                    [ session sid ])

        member internal store.ReadyGroupSessions() =
            store.ReadTransaction(fun tx ->
                query tx ("SELECT DISTINCT session_id FROM group_wakes w WHERE " + eligible) [] (fun r ->
                    SessionId(r.GetString 0)))

        member internal store.GroupWakeCandidate(sid) =
            store.ReadTransaction(fun tx -> wakeCandidate tx sid)

        member internal store.ClaimGroupWake(candidate: WakeCandidate, readable: Set<string>, now) =
            let sid = candidate.reader.id

            store.Write(fun tx ->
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
                    let row = (getWithMembers (fun _ _ -> actual.members) tx wake.groupId).Value
                    let recipient = row.members |> List.find (fun m -> m.sessionId = sid)

                    let trees =
                        actual.trees
                        |> List.filter (fun tree -> readable.Contains tree.id)
                        |> List.choose (fun tree -> tree.ownerSession |> Option.map (fun owner -> owner, tree.id))
                        |> Map.ofList

                    let messages =
                        history tx row.id recipient.deliveredSeq 65
                        |> List.takeWhile (fun message -> message.seq <= wake.triggerSeq)

                    let text, through =
                        match GroupTimeline.timeline row recipient trees wake messages with
                        | GroupTimeline.Ready timeline -> timeline
                        | GroupTimeline.NeedsTriggerTail finish ->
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
                        StoreMessages.insertMessageWithId
                            true
                            wake.inputId
                            tx
                            sid
                            current.head
                            0L
                            (StoreMessages.Admission.Internal None)
                            body
                            now

                    StoreMessages.setHead tx sid stored.message true
                    let args = [ session sid; "@seq", box through ]

                    execute tx "UPDATE group_members SET delivered_seq=@seq WHERE session_id=@session" args
                    |> ignore

                    execute
                        tx
                        "UPDATE group_wakes SET attached_seq=@seq WHERE input_id=@input"
                        [ input wake.inputId; "@seq", box through ]
                    |> ignore

                    Some({ wake with attachedSeq = Some through }, stored)
                | _ -> None)

        member internal store.OwnsGroupWake(receipt) =
            store.ReadTransaction(fun tx ->
                hasRow
                    tx
                    "SELECT 1 FROM group_wakes WHERE input_id=@input AND attached_seq IS NOT NULL"
                    [ input receipt ])

        member internal store.AppendGroupReply(session, receipt, posted, turn, now) =
            let text = Part.text turn.parts

            store.Write(fun tx ->
                let current = StoreSessions.sessionIn tx session |> Option.get

                let assistant =
                    StoreMessages.appendAfter tx session current.head [ MessageBody.Assistant turn, None, now ]
                    |> List.exactlyOne

                let post =
                    attachedWake tx receipt
                    |> Option.bind (fun wake -> completeTurn tx wake posted assistant.message.id text now)

                assistant, post)

        member internal store.CancelGroupWake(receipt) =
            store.Write(fun tx -> completeWake tx receipt)

        member internal store.RecoverGroupWakes(now) =
            store.Write(fun tx ->
                for w in wakes tx "attached_seq IS NOT NULL" [] do
                    completeWake tx w.inputId
                    let (MessageId receipt) = w.inputId
                    let notice = "An agent turn may have been interrupted before the host restarted."

                    append
                        tx
                        w.groupId
                        "system"
                        None
                        "System"
                        notice
                        (Some
                            {
                                id = "recover:" + receipt
                                nonInteractive = false
                                digest = notice
                            })
                        now
                    |> ignore

                cancelWhere
                    tx
                    """NOT EXISTS(SELECT 1 FROM group_members m JOIN groups g ON g.id=m.group_id JOIN sessions s ON s.id=m.session_id
                                  WHERE m.session_id=w.session_id AND m.group_id=w.group_id AND m.muted=0 AND g.archived=0 AND s.closed=0)"""
                    [])
