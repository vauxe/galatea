namespace Galatea.App.Backend

open System
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Protocol

type internal PreparedGroupMember =
    {
        sessionId: SessionId
        handle: string
        isCoordinator: bool
        acquire: unit -> Result<Galatea.Agent.GroupMemberEdit * WorktreeRef option, string>
    }

module internal GroupListing =
    let page cursor (load: string -> bool -> GroupSummary list) =
        let start =
            match cursor with
            | None -> Ok("", 0)
            | Some(text: string) ->
                match text.Split(':', 2) with
                | [| offset; id |] when id <> "" ->
                    match Int32.TryParse offset with
                    | true, n when n >= 0 -> Ok(id, n)
                    | _ -> Error "Invalid group list cursor."
                | _ -> Error "Invalid group list cursor."

        result {
            let! startId, offset = start

            let rec batches start inclusive =
                seq {
                    let batch = load start inclusive
                    yield! batch

                    match List.tryLast batch with
                    | Some last -> yield! batches last.group_id false
                    | None -> ()
                }

            use rows = (batches startId true).GetEnumerator()
            let budget = ClientLimits.maxReplyUtf8Bytes

            let rec collect bytes acc =
                if not (rows.MoveNext()) then
                    GroupReply.Listed(List.rev acc, None)
                else
                    let row = rows.Current

                    let skipped =
                        if row.group_id = startId then
                            min offset row.handles.Length
                        else
                            0

                    let row =
                        if skipped = 0 then
                            row
                        else
                            { row with
                                handles = List.skip skipped row.handles
                            }

                    let size = (HostJson.serializeToUtf8Bytes row).Length + 1

                    let cursor (index: int) =
                        Some(string<int> index + ":" + row.group_id)

                    if bytes + int64 size <= int64 budget then
                        collect (bytes + int64 size) (row :: acc)
                    elif not acc.IsEmpty then
                        GroupReply.Listed(List.rev acc, cursor skipped)
                    else
                        // A single group's handles can themselves span several frames.
                        let header = (HostJson.serializeToUtf8Bytes { row with handles = [] }).Length

                        let rec prefix left taken rest =
                            match rest with
                            | [] -> List.rev taken
                            | handle :: tail ->
                                let cost = (HostJson.serializeToUtf8Bytes handle).Length + 1

                                if cost > left then
                                    List.rev taken
                                else
                                    prefix (left - cost) (handle :: taken) tail

                        let handles = prefix (budget - header) [] row.handles
                        GroupReply.Listed([ { row with handles = handles } ], cursor (skipped + handles.Length))

            return collect 0L []
        }

module internal GroupProjection =
    let groupKey (GroupId key) = key
    let sessionKey = BackendProjection.sessionText

    let wireMessage (m: GroupMessageRecord) : GroupMessage =
        {
            group_id = groupKey m.groupId
            seq = m.seq
            id = m.id
            handle = m.handle
            content = m.content
            created_at = m.createdAt.ToUnixTimeMilliseconds()
            session_id = Option.map sessionKey m.sessionId
            sender_kind =
                match m.senderKind with
                | Galatea.Agent.GroupActorKind.User -> GroupActorKind.User
                | Galatea.Agent.GroupActorKind.System -> GroupActorKind.System
                | Galatea.Agent.GroupActorKind.Agent -> GroupActorKind.Agent
        }

    let previewQuestion (question: QuestionSnapshot) =
        // JSON escaping can expand a UTF-8 byte to six bytes. Keep group previews small even at that rate.
        let prefix = UnicodeText.prefixUtf8Bytes 4_096L question.text

        if prefix.Length = question.text.Length then
            question
        else
            { question with
                text = prefix + "\n[…] See the Session for the full question."
            }

    let snapshot (host: Host) (store: Store) question (row: GroupRecord) : GroupSnapshot =
        let pending =
            host.GroupPendingWakes row.id
            |> List.filter _.attachedSeq.IsNone
            |> List.countBy _.sessionId
            |> Map.ofList

        {
            group_id = groupKey row.id
            title = row.title
            archived = row.archived
            created_at = row.createdAt.ToUnixTimeMilliseconds()
            updated_at = row.updatedAt.ToUnixTimeMilliseconds()
            latest_seq = row.latestSeq
            members =
                [
                    for m in row.members do
                        let workspace =
                            store.Session m.sessionId
                            |> Option.map _.settings.workspace
                            |> Option.defaultValue Workspace.None

                        let active = host.IsGroupTurnActive m.sessionId

                        yield
                            {
                                session_id = sessionKey m.sessionId
                                handle = m.handle
                                is_coordinator = m.isCoordinator
                                workspace = BackendProjection.groupWorkspace workspace
                                worktree_id = Workspace.worktreeRef workspace |> Option.map _.id
                                muted = m.muted
                                state = host.State m.sessionId |> Option.map BackendProjection.runState
                                pending_wakes = defaultArg (pending.TryFind m.sessionId) 0
                                turn_active = Some active
                                question =
                                    if active then
                                        question m.sessionId |> Option.map previewQuestion
                                    else
                                        None
                            }
                ]
        }

    let private coreOrder =
        function
        | GroupOrder.Parallel -> Galatea.Agent.GroupOrder.Parallel
        | GroupOrder.Serial -> Galatea.Agent.GroupOrder.Serial

    let private coreDispatch =
        function
        | GroupDispatch.NoteOnly -> Galatea.Agent.GroupDispatch.NoteOnly
        | GroupDispatch.Coordinator -> Galatea.Agent.GroupDispatch.Coordinator
        | GroupDispatch.All order -> Galatea.Agent.GroupDispatch.All(coreOrder order)
        | GroupDispatch.Handles(names, order) -> Galatea.Agent.GroupDispatch.Handles(names, coreOrder order)

    let request (host: Host) snapshot discard prepareMember id command =
        let get group =
            host.GetGroup(GroupId group) |> ofOption "Group is unavailable."

        let save retained specs commit =
            result {
                let! planned = traverse prepareMember specs

                let roster =
                    retained
                    @ (planned |> List.map (fun m -> m.sessionId, m.handle, m.isCoordinator))

                let handles = roster |> List.map (fun (_, name, _) -> name.ToLowerInvariant())
                let sessions = roster |> List.map (fun (sid, _, _) -> sid)
                do! check (List.distinct handles = handles) "Member handles must be unique."
                do! check (List.distinct sessions = sessions) "Member Sessions must be unique."

                do!
                    check
                        (roster
                         |> List.filter (fun (_, _, coordinator) -> coordinator)
                         |> List.length
                         |> (>=) 1)
                        "A Group can have one coordinator."

                let acquired = ResizeArray<WorktreeRef>()
                let mutable committed = false

                try
                    let! edits =
                        planned
                        |> traverse (fun member_ ->
                            member_.acquire ()
                            |> Result.map (fun (edit, tree) ->
                                Option.iter acquired.Add tree
                                edit))

                    let! row = commit edits
                    committed <- true
                    return GroupReply.Saved(snapshot row)
                finally
                    if not committed then
                        let failures =
                            [
                                for wt in acquired do
                                    match discard wt with
                                    | Ok() -> ()
                                    | Error reason -> yield wt.path + ": " + reason
                            ]

                        if not failures.IsEmpty then
                            raise (IO.IOException(String.concat "\n" failures))
            }

        match command with
        | GroupRequest.CreateFromPreset _ -> invalidOp "Resolve the preset before creating a group."
        | GroupRequest.Create(title, specs) ->
            save [] specs (fun edits -> host.CreateGroup(GroupId(Guid.NewGuid().ToString("N")), title, edits))
        | GroupRequest.Edit(group, changes) ->
            let edits =
                changes.members
                |> List.map (function
                    | GroupMemberEdit.Remove id -> Galatea.Agent.GroupMemberEdit.Remove(SessionId id)
                    | GroupMemberEdit.SetMuted(id, mute) -> Galatea.Agent.GroupMemberEdit.SetMuted(SessionId id, mute)
                    | GroupMemberEdit.SetCoordinator id -> Galatea.Agent.GroupMemberEdit.SetCoordinator(SessionId id))

            get group
            |> Result.bind (fun existing ->
                let removed =
                    edits
                    |> List.choose (function
                        | Galatea.Agent.GroupMemberEdit.Remove sid -> Some sid
                        | _ -> None)
                    |> Set.ofList

                let promotion =
                    edits
                    |> List.tryPick (function
                        | Galatea.Agent.GroupMemberEdit.SetCoordinator sid -> Some sid
                        | _ -> None)

                let retained =
                    existing.members
                    |> List.filter (fun m -> not (removed.Contains m.sessionId))
                    |> List.map (fun m ->
                        m.sessionId,
                        m.handle,
                        (match promotion with
                         | Some sid -> sid = m.sessionId
                         | None -> m.isCoordinator && not changes.clear_coordinator))

                save retained changes.additions (fun additions ->
                    host.EditGroup(
                        GroupId group,
                        {
                            title = changes.title
                            archived = changes.archived
                            clearCoordinator = changes.clear_coordinator
                            members = edits @ additions
                        }
                    )))
        | GroupRequest.List cursor ->
            GroupListing.page cursor (fun start inclusive ->
                host.GroupSummariesFrom(start, inclusive, 128)
                |> List.map (fun row ->
                    {
                        group_id = groupKey row.id
                        title = row.title
                        archived = row.archived
                        coordinator = row.coordinator
                        handles = row.handles
                        updated_at = row.updatedAt.ToUnixTimeMilliseconds()
                    }))
        | GroupRequest.Subscribe group ->
            traverseOption (get >> Result.map snapshot) group
            |> Result.map GroupReply.Subscribed
        | GroupRequest.Delete group ->
            host.DeleteGroup(GroupId group)
            |> Result.map (fun () -> GroupReply.Deleted group)
        | GroupRequest.Post(group, content, dispatch) ->
            host.PostGroupMessage(GroupId group, content, coreDispatch dispatch, postId = id)
            |> Result.map (wireMessage >> GroupReply.Posted)
        | GroupRequest.Continue group ->
            host.ContinueGroup(GroupId group)
            |> Result.map (fun () -> GroupReply.Continued group)
        | GroupRequest.History(group, after) ->
            get group
            |> Result.map (fun _ ->
                let limit = GroupLimits.historyPageSize

                let rows =
                    host.GroupHistory(GroupId group, defaultArg after 0L, limit + 1)
                    |> List.map wireMessage

                let messages = List.truncate limit rows

                GroupReply.History
                    {
                        group_id = group
                        messages = messages
                        next_after =
                            if rows.Length > limit then
                                Some((List.last messages).seq)
                            else
                                None
                    })
