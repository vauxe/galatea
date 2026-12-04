namespace Galatea.Protocol

open System
open System.IO
open System.Text.Json.Serialization
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type Profile =
    {
        name: string
        display_name: string option
        provider: string option
        model: string option
        reasoning_effort: string option
        permission_mode: SessionPermissionMode option
        tools: string list option
        raw_prompt: bool option
        system_prompt: string
    }

[<RequireQualifiedAccess>]
type ProfileRequest =
    | List
    | Get of name: string
    | Save of profile: Profile
    | Delete of name: string

[<RequireQualifiedAccess>]
type ProfileReply =
    | Listed of names: string list
    | Found of profile: Profile
    | Saved of profile: Profile
    | Deleted of name: string

module internal CollaborationChecks =
    let handle path (value: string) =
        check
            (Galatea.GroupHandle.isValid value)
            (path + " must be a 1–64 character ASCII identifier and cannot be all.")
        |> Result.map (fun () -> value)

    let profile (profile: Profile) =
        result {
            let! _ = RequestChecks.profileName "$.profile.name" profile.name

            let! _ =
                traverseOption (RequestChecks.identity "$.profile.display_name") profile.display_name

            do! RequestChecks.modelOptions profile.provider profile.model profile.reasoning_effort
            do! RequestChecks.toolNames "$.tools" profile.tools
            do! RequestChecks.instructionText "$.profile.system_prompt" profile.system_prompt
            return profile
        }

    let sessionHandle profile selector id =
        profile
        |> Option.orElseWith (fun () -> selector |> Option.filter (fun name -> Result.isOk (handle "$.handle" name)))
        |> Option.defaultValue id

module Profile =
    let validate = CollaborationChecks.profile

module ProfileRequest =
    let validate request =
        result {
            match request with
            | ProfileRequest.Get name
            | ProfileRequest.Delete name ->
                let! _ = RequestChecks.profileName "$.name" name
                ()
            | ProfileRequest.Save profile ->
                let! _ = CollaborationChecks.profile profile
                ()
            | ProfileRequest.List -> ()

            return request
        }


    let matches request reply =
        match request, reply with
        | ProfileRequest.List, ProfileReply.Listed _ -> true
        | ProfileRequest.Get name, ProfileReply.Found profile
        | ProfileRequest.Save { name = name }, ProfileReply.Saved profile -> name = profile.name
        | ProfileRequest.Delete name, ProfileReply.Deleted deleted -> name = deleted
        | _ -> false

[<RequireQualifiedAccess>]
type GroupOrder =
    | Parallel
    | Serial

    member this.key =
        match this with
        | GroupOrder.Parallel -> "parallel"
        | GroupOrder.Serial -> "serial"

    static member internal ofWireKey =
        function
        | "parallel" -> Some GroupOrder.Parallel
        | "serial" -> Some GroupOrder.Serial
        | _ -> None

    static member parse value =
        GroupOrder.ofWireKey value |> ofOption "Unknown group order."


[<RequireQualifiedAccess>]
type GroupActorKind =
    | User
    | Agent
    | System

    member this.key =
        match this with
        | GroupActorKind.User -> "user"
        | GroupActorKind.Agent -> "agent"
        | GroupActorKind.System -> "system"

    static member internal ofWireKey =
        function
        | "user" -> Some GroupActorKind.User
        | "agent" -> Some GroupActorKind.Agent
        | "system" -> Some GroupActorKind.System
        | _ -> None

    static member parse value =
        GroupActorKind.ofWireKey value |> ofOption "Unknown group actor kind."


[<RequireQualifiedAccess>]
type GroupWorkspace =
    | None
    | DirRo
    | DirRw
    | Worktree

    member this.key =
        match this with
        | GroupWorkspace.None -> "none"
        | GroupWorkspace.DirRo -> "dir_ro"
        | GroupWorkspace.DirRw -> "dir_rw"
        | GroupWorkspace.Worktree -> "worktree"


type GroupPresetMember =
    {
        handle: string
        role_prompt: string option
        profile: string option
        is_coordinator: bool
        workspace: GroupWorkspace
        provider: string option
        model: string option
        reasoning_effort: Change<string>
    }

type GroupPreset =
    {
        name: string
        title: string
        members: GroupPresetMember list
    }

[<RequireQualifiedAccess>]
type GroupPresetRequest =
    | List
    | Get of name: string
    | Save of preset: GroupPreset
    | SaveGroup of name: string * group_id: string
    | Delete of name: string

[<RequireQualifiedAccess>]
type GroupPresetReply =
    | Listed of names: string list
    | Found of preset: GroupPreset
    | Saved of preset: GroupPreset
    | Deleted of name: string

type InlineAgentSpec =
    {
        handle: string
        role_prompt: string option
        profile: string option
        is_coordinator: bool
        workspace: GroupWorkspace
        workdir: string option
        provider: string option
        model: string option
        reasoning_effort: Change<string>
    }

[<RequireQualifiedAccess>]
type GroupMemberSpec =
    | ExistingSession of session_id: string * handle: string option * is_coordinator: bool
    | InlineAgent of spec: InlineAgentSpec

type GroupMember =
    {
        session_id: string
        handle: string
        is_coordinator: bool
        worktree_id: string option
        workspace: GroupWorkspace
        muted: bool
        state: SessionRunState option
        pending_wakes: int
        turn_active: bool option
        question: QuestionSnapshot option
    }

type GroupSnapshot =
    {
        group_id: string
        title: string
        archived: bool
        created_at: int64
        updated_at: int64
        latest_seq: int64
        members: GroupMember list
    }

type GroupSummary =
    {
        group_id: string
        title: string
        archived: bool
        coordinator: string option
        handles: string list
        updated_at: int64
    }

module internal GroupSummary =
    let ofSnapshot (snapshot: GroupSnapshot) =
        {
            group_id = snapshot.group_id
            title = snapshot.title
            coordinator = snapshot.members |> List.tryFind _.is_coordinator |> Option.map _.handle
            archived = snapshot.archived
            handles = List.map _.handle snapshot.members
            updated_at = snapshot.updated_at
        }

[<RequireQualifiedAccess>]
type GroupDispatch =
    | NoteOnly
    | Coordinator
    | All of order: GroupOrder
    | Handles of handles: string list * order: GroupOrder

type GroupMessage =
    {
        group_id: string
        seq: int64
        id: string
        sender_kind: GroupActorKind
        session_id: string option
        handle: string
        content: string
        created_at: int64
    }

type GroupHistory =
    {
        group_id: string
        messages: GroupMessage list
        next_after: int64 option
    }

module GroupHistory =
    let advances after (page: GroupHistory) =
        let rec loop previous messages =
            match messages with
            | (row: GroupMessage) :: rest -> row.group_id = page.group_id && row.seq > previous && loop row.seq rest
            | [] ->
                page.next_after
                |> Option.forall (fun cursor -> not page.messages.IsEmpty && cursor = previous)

        loop after page.messages


[<RequireQualifiedAccess>]
type GroupMemberEdit =
    | Remove of session_id: string
    | SetMuted of session_id: string * muted: bool

    | SetCoordinator of session_id: string

    member this.sessionId =
        match this with
        | GroupMemberEdit.Remove id
        | GroupMemberEdit.SetCoordinator id
        | GroupMemberEdit.SetMuted(id, _) -> id

type GroupEdit =
    {
        title: string option
        clear_coordinator: bool
        archived: bool option
        additions: GroupMemberSpec list
        members: GroupMemberEdit list
    }

[<RequireQualifiedAccess>]
type GroupRequest =
    | List of cursor: string option
    | Create of title: string * members: GroupMemberSpec list
    | CreateFromPreset of name: string * workdir: string
    | Edit of group_id: string * changes: GroupEdit
    | Delete of group_id: string
    | Post of group_id: string * content: string * dispatch: GroupDispatch
    | Continue of group_id: string
    | History of group_id: string * after: int64 option
    | Subscribe of group_id: string option

[<RequireQualifiedAccess>]
type GroupReply =
    | Listed of groups: GroupSummary list * next_cursor: string option
    | Saved of snapshot: GroupSnapshot
    | Deleted of group_id: string
    | Posted of message: GroupMessage
    | Continued of group_id: string
    | History of page: GroupHistory
    | Subscribed of snapshot: GroupSnapshot option

module internal GroupLimits =
    let maximumContentBytes = 16_384L
    let historyPageSize = 8

    let content text =
        check
            (not (RequestChecks.isBlank text)
             && (RequestChecks.utf8Length text
                 |> Option.exists (fun bytes -> int64 bytes <= maximumContentBytes)))
            "$.content must be nonempty and at most 16 KiB of UTF-8."

    let title text = RequestChecks.identity "$.title" text

module GroupRequest =
    let private identify = RequestChecks.identity "$.group_id"
    let private handle = CollaborationChecks.handle "$.handle"
    let private sessionId = RequestChecks.identity "$.session_id"

    let private validateMember =
        function
        | GroupMemberSpec.ExistingSession(session, name, _) ->
            result {
                let! _ = RequestChecks.identity "$.session_id" session
                let! _ = traverseOption handle name
                return ()
            }
        | GroupMemberSpec.InlineAgent spec ->
            result {
                let! _ = handle spec.handle
                let! _ = traverseOption (RequestChecks.profileName "$.profile") spec.profile

                let! _ = traverseOption (RequestChecks.nonBlank "$.workdir") spec.workdir

                do!
                    check
                        (spec.workspace = GroupWorkspace.None
                         || (spec.workdir |> Option.exists Path.IsPathFullyQualified))
                        "$.workdir must be an absolute path for coding members."

                let! _ =
                    traverseOption
                        (RequestChecks.boundedText "$.role_prompt" ClientLimits.maxInstructionsUtf8Bytes)
                        spec.role_prompt

                do! RequestChecks.modelOptions spec.provider spec.model (Change.apply None spec.reasoning_effort)
            }

    let private validateAdditions specs =
        result {
            let! _ = traverse validateMember specs

            let roles, handles =
                specs
                |> List.map (function
                    | GroupMemberSpec.ExistingSession(_, handle, role) -> role, handle
                    | GroupMemberSpec.InlineAgent spec -> spec.is_coordinator, Some spec.handle)
                |> List.unzip

            let names =
                handles |> List.choose id |> List.map (fun handle -> handle.ToLowerInvariant())

            do! check (List.distinct names = names) "Member handles must be unique."

            do! check (roles |> List.filter id |> List.length |> (>=) 1) "A group can have one coordinator."
        }

    let validate request =
        result {
            match request with
            | GroupRequest.List cursor ->
                let! _ = traverseOption (RequestChecks.identity "$.cursor") cursor
                ()
            | GroupRequest.CreateFromPreset(name, workdir) ->
                let! _ = RequestChecks.profileName "$.name" name
                do! check (Path.IsPathFullyQualified workdir) "$.workdir must be absolute."
            | GroupRequest.Create(title, members) ->
                let! _ = GroupLimits.title title
                do! validateAdditions members
            | GroupRequest.Edit(group, changes) ->
                let! _ = identify group
                let! _ = traverseOption GroupLimits.title changes.title
                let ids = changes.members |> List.map _.sessionId

                let rosterEdits =
                    changes.members
                    |> List.choose (function
                        | GroupMemberEdit.SetCoordinator _ -> None
                        | edit -> Some edit.sessionId)

                let promotions =
                    changes.members
                    |> List.choose (function
                        | GroupMemberEdit.SetCoordinator sid -> Some sid
                        | _ -> None)

                do! check (promotions.Length <= 1) "Choose one coordinator."

                do! check (List.distinct rosterEdits = rosterEdits) "$.members must contain unique roster edits."

                let! _ = traverse sessionId ids
                do! validateAdditions changes.additions
            | GroupRequest.Delete group
            | GroupRequest.Continue group ->
                let! _ = identify group
                ()
            | GroupRequest.Post(group, content, dispatch) ->
                let! _ = identify group
                do! GroupLimits.content content

                match dispatch with
                | GroupDispatch.Handles(names, _) ->
                    do! check (not names.IsEmpty) "At least one handle is required."
                    let! _ = traverse handle names
                    ()
                | _ -> ()
            | GroupRequest.History(group, after) ->
                let! _ = identify group
                let! _ = RequestChecks.nonnegative "$.after" after
                ()
            | GroupRequest.Subscribe group ->
                let! _ = traverseOption identify group
                ()

            return request
        }

    let matches request reply =
        match request, reply with
        | GroupRequest.List cursor, GroupReply.Listed(_, next) -> next.IsNone || next <> cursor
        | GroupRequest.CreateFromPreset _, GroupReply.Saved _
        | GroupRequest.Create _, GroupReply.Saved _ -> true
        | GroupRequest.Edit(id, _), GroupReply.Saved snapshot -> id = snapshot.group_id
        | GroupRequest.Delete id, GroupReply.Deleted deleted
        | GroupRequest.Continue id, GroupReply.Continued deleted -> id = deleted
        | GroupRequest.Post(id, content, _), GroupReply.Posted message ->
            id = message.group_id
            && message.sender_kind = GroupActorKind.User
            && message.session_id.IsNone
            && message.content = content
        | GroupRequest.History(id, after), GroupReply.History page ->
            id = page.group_id && GroupHistory.advances (defaultArg after 0L) page
        | GroupRequest.Subscribe group, GroupReply.Subscribed snapshot ->
            group = Option.map (fun (row: GroupSnapshot) -> row.group_id) snapshot
        | _ -> false

module GroupPreset =
    let internal withWorkdir (m: GroupPresetMember) workdir =
        GroupMemberSpec.InlineAgent
            {
                handle = m.handle
                is_coordinator = m.is_coordinator
                workspace = m.workspace
                workdir = if m.workspace = GroupWorkspace.None then None else workdir
                profile = m.profile
                role_prompt = m.role_prompt
                provider = m.provider
                model = m.model
                reasoning_effort = m.reasoning_effort
            }

    let memberSpec workdir member_ = withWorkdir member_ (Some workdir)

    let validate (preset: GroupPreset) =
        result {
            let! _ = RequestChecks.profileName "$.name" preset.name

            let! _ =
                GroupRequest.validate (GroupRequest.Create(preset.title, List.map (memberSpec "/") preset.members))

            return preset
        }

module GroupPresetRequest =
    let validate request =
        result {
            match request with
            | GroupPresetRequest.List -> ()
            | GroupPresetRequest.Get name
            | GroupPresetRequest.Delete name ->
                let! _ = RequestChecks.profileName "$.name" name
                ()
            | GroupPresetRequest.SaveGroup(name, group) ->
                let! _ = RequestChecks.profileName "$.name" name
                let! _ = RequestChecks.identity "$.group_id" group
                ()
            | GroupPresetRequest.Save preset ->
                let! _ = GroupPreset.validate preset
                ()

            return request
        }

    let matches request reply =
        match request, reply with
        | GroupPresetRequest.List, GroupPresetReply.Listed _ -> true
        | GroupPresetRequest.Get name, GroupPresetReply.Found preset
        | GroupPresetRequest.SaveGroup(name, _), GroupPresetReply.Saved preset
        | GroupPresetRequest.Save { name = name }, GroupPresetReply.Saved preset -> name = preset.name
        | GroupPresetRequest.Delete name, GroupPresetReply.Deleted deleted -> name = deleted
        | _ -> false

[<RequireQualifiedAccess>]
type WorktreeStatus =
    | Creating
    | Active
    | Clean
    | Merged
    | Dirty
    | Unmerged
    | Missing
    | Reclaimed
    | Foreign

    member this.key =
        match this with
        | WorktreeStatus.Creating -> "creating"
        | WorktreeStatus.Active -> "active"
        | WorktreeStatus.Clean -> "clean"
        | WorktreeStatus.Merged -> "merged"
        | WorktreeStatus.Dirty -> "dirty"
        | WorktreeStatus.Unmerged -> "unmerged"
        | WorktreeStatus.Missing -> "missing"
        | WorktreeStatus.Reclaimed -> "reclaimed"
        | WorktreeStatus.Foreign -> "foreign"


type WorktreeSnapshot =
    {
        id: string
        owner_session: string option
        owner_title: string option
        repo_root: string
        path: string
        base_commit: string
        state: SnapshotWorktreeState
        status: WorktreeStatus
        ahead_commits: int option
        borrowers: int
        diff_summary: string option
        created_at: int64
        updated_at: int64
    }

[<RequireQualifiedAccess>]
type WorktreeRequest =
    | List of cursor: string option * page_size: int option
    | Apply of worktree_id: string * target_dir: string * reclaim: bool
    | Reclaim of worktree_id: string
    | Prune of all_sealed: bool

type WorktreePruneFailure = { worktree_id: string; reason: string }

[<RequireQualifiedAccess>]
type WorktreeReply =
    | Listed of worktrees: WorktreeSnapshot list * cursor: string option
    | Applied of worktree: WorktreeSnapshot * target_dir: string * stat: string
    | Reclaimed of worktree: WorktreeSnapshot
    | Pruned of reclaimed_ids: string list * skipped_ids: string list * failed: WorktreePruneFailure list

module WorktreeRequest =
    let validate =
        function
        | WorktreeRequest.List(cursor, size) as request ->
            result {
                let! _ = traverseOption (RequestChecks.identity "$.cursor") cursor
                do! check (size |> Option.forall (fun n -> n >= 1 && n <= 100)) "$.page_size must be between 1 and 100."
                return request
            }
        | WorktreeRequest.Apply(id, dir, _) as request ->
            result {
                let! _ = RequestChecks.worktreeId "$.worktree_id" id
                let! _ = RequestChecks.boundedText "$.target_dir" 4096 dir

                do!
                    check
                        (not (Seq.exists Char.IsControl dir) && Path.IsPathFullyQualified dir)
                        "$.target_dir must be an absolute path without control characters."

                return request
            }
        | WorktreeRequest.Reclaim id ->
            RequestChecks.worktreeId "$.worktree_id" id
            |> Result.map WorktreeRequest.Reclaim
        | request -> Ok request

    let matches request reply =
        match request, reply with
        | WorktreeRequest.List _, WorktreeReply.Listed _
        | WorktreeRequest.Prune _, WorktreeReply.Pruned _ -> true
        | WorktreeRequest.Apply(id, dir, _), WorktreeReply.Applied(tree, target, _) -> id = tree.id && dir = target
        | WorktreeRequest.Reclaim id, WorktreeReply.Reclaimed tree -> id = tree.id
        | _ -> false
