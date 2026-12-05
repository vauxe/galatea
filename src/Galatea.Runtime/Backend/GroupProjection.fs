namespace Galatea.App.Backend

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Protocol

[<RequireQualifiedAccess>]
type internal MemberWorkspace =
    | Prepared of GroupMemberSession
    | Checkout of Settings * repository: string

type internal PreparedGroupMember =
    {
        sessionId: SessionId
        handle: string
        isCoordinator: bool
        defaultTools: (unit -> Set<string>) option
        workspace: MemberWorkspace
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

                    let size = (JsonCodec.encodeToBytes ProtocolCodecs.groupSummary row).Length + 1

                    let cursor (index: int) =
                        Some(string<int> index + ":" + row.group_id)

                    if bytes + int64 size <= int64 budget then
                        collect (bytes + int64 size) (row :: acc)
                    elif not acc.IsEmpty then
                        GroupReply.Listed(List.rev acc, cursor skipped)
                    else
                        // A single group's handles can themselves span several frames.
                        let header =
                            (JsonCodec.encodeToBytes ProtocolCodecs.groupSummary { row with handles = [] }).Length

                        let rec prefix left taken rest =
                            match rest with
                            | [] -> List.rev taken
                            | handle :: tail ->
                                let cost = (JsonCodec.encodeToBytes JsonCodec.string handle).Length + 1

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

    let snapshot (row: GroupRecord) (wakes: GroupWake list) facts : GroupSnapshot =
        let pending =
            wakes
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
                    for (m: GroupMemberRecord), workspace, state, active, question in facts do
                        yield
                            {
                                session_id = sessionKey m.sessionId
                                handle = m.handle
                                is_coordinator = m.isCoordinator
                                workspace = BackendProjection.groupWorkspace workspace
                                worktree_id = Workspace.worktreeRef workspace |> Option.map _.id
                                muted = m.muted
                                state = state |> Option.map BackendProjection.runState
                                pending_wakes = defaultArg (pending.TryFind m.sessionId) 0
                                turn_active = Some active
                                question =
                                    if active then
                                        question |> Option.map previewQuestion
                                    else
                                        None
                            }
                ]
        }

module internal GroupCommands =
    open GroupProjection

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

    let request (host: Host) snapshot acquire discard prepareMember id command (ct: CancellationToken) =
        let get group =
            host.GetGroup(GroupId group) |> ofOption "Group is unavailable."

        let acquireMembers planned commit =
            let acquired = ResizeArray<WorktreeRef>()
            let mutable committed = false

            let rec acquireAll edits remaining =
                task {
                    ct.ThrowIfCancellationRequested()

                    match remaining with
                    | [] ->
                        let result = commit (fun () -> List.rev edits |> List.map (fun edit -> edit ()))
                        committed <- Result.isOk result
                        return result |> Result.bind snapshot |> Result.map GroupReply.Saved
                    | m :: rest ->
                        let add binding () =
                            let binding =
                                match binding, m.defaultTools with
                                | GroupMemberSession.Create(id, settings), Some current ->
                                    GroupMemberSession.Create(id, { settings with tools = current () })
                                | _ -> binding

                            Galatea.Agent.GroupMemberEdit.Add(binding, m.handle, m.isCoordinator)

                        match m.workspace with
                        | MemberWorkspace.Prepared binding -> return! acquireAll (add binding :: edits) rest
                        | MemberWorkspace.Checkout(settings, path) ->
                            match! acquire m.sessionId path ct with
                            | Error reason -> return Error reason
                            | Ok wt ->
                                acquired.Add wt

                                let next =
                                    { settings with
                                        workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                                    }

                                return! acquireAll (add (GroupMemberSession.Create(m.sessionId, next)) :: edits) rest
                }

            let rollback () =
                task {
                    if not committed then
                        let failures = ResizeArray<string>()

                        for wt in acquired do
                            try
                                match! discard wt with
                                | Ok() -> ()
                                | Error reason -> failures.Add(wt.path + ": " + reason)
                            // boundary: Finish every independent checkout rollback before reporting cleanup failures.
                            with failure ->
                                failures.Add(wt.path + ": " + failure.Message)

                        if failures.Count <> 0 then
                            raise (IO.IOException(String.concat "\n" failures))
                }

            task {
                let attempt = acquireAll [] planned
                // Join even a cancelled checkout before rollback, then propagate its original result.
                do! (attempt :> Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing)
                do! rollback ()
                return! attempt
            }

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

                return planned
            }
            |> function
                | Error reason -> Task.FromResult(Error reason)
                | Ok planned -> acquireMembers planned commit

        match command with
        | GroupRequest.CreateFromPreset _ -> invalidOp "Resolve the preset before creating a group."
        | GroupRequest.Create(title, specs) ->
            save [] specs (fun edits -> host.CreatePreparedGroup(GroupId(Guid.NewGuid().ToString("N")), title, edits))
        | GroupRequest.Edit(group, changes) ->
            let edits =
                changes.members
                |> List.map (function
                    | GroupMemberEdit.Remove id -> Galatea.Agent.GroupMemberEdit.Remove(SessionId id)
                    | GroupMemberEdit.SetMuted(id, mute) -> Galatea.Agent.GroupMemberEdit.SetMuted(SessionId id, mute)
                    | GroupMemberEdit.SetCoordinator id -> Galatea.Agent.GroupMemberEdit.SetCoordinator(SessionId id))

            match get group with
            | Error reason -> Task.FromResult(Error reason)
            | Ok existing ->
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
                    host.EditPreparedGroup(
                        GroupId group,
                        (fun () ->
                            {
                                title = changes.title
                                archived = changes.archived
                                clearCoordinator = changes.clear_coordinator
                                members = edits @ additions ()
                            })
                    ))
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
            |> Task.FromResult
        | GroupRequest.Subscribe _ -> invalidOp "Capture subscriptions at the publication boundary."
        | GroupRequest.Delete group ->
            host.DeleteGroup(GroupId group)
            |> Result.map (fun () -> GroupReply.Deleted group)
            |> Task.FromResult
        | GroupRequest.Post(group, content, dispatch) ->
            host.PostGroupMessage(GroupId group, content, coreDispatch dispatch, postId = id)
            |> Result.map (wireMessage >> GroupReply.Posted)
            |> Task.FromResult
        | GroupRequest.Continue group ->
            host.ContinueGroup(GroupId group)
            |> Result.map (fun () -> GroupReply.Continued group)
            |> Task.FromResult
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
            |> Task.FromResult
