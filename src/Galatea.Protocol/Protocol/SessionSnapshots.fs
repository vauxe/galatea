namespace Galatea.Protocol

open System
open System.Text.Json.Serialization
open Galatea.App.Common

type HostSnapshot = { instance: string }

type BindingSnapshot =
    {
        provider: string option
        model: string
        reasoning_effort: string option
        tools: string list
        permission_mode: SessionPermissionMode
    }

type ContextSnapshot =
    {
        estimated_tokens: int64 option
        window_tokens: int64
    }

[<RequireQualifiedAccess>]
type QuestionKind =
    | Prompt
    | Approval

    member this.key =
        match this with
        | QuestionKind.Prompt -> "prompt"
        | QuestionKind.Approval -> "approval"


type QuestionSnapshot =
    {
        id: string
        kind: QuestionKind
        text: string
        options: string list
    }

module internal QuestionSnapshot =
    let denyAnswer = "Deny"
    let approveAnswer = "Approve once"
    let alwaysAnswer = "Always allow"

    let isApproval (question: QuestionSnapshot) = question.kind = QuestionKind.Approval

[<RequireQualifiedAccess>]
type TodoStatus =
    | Pending
    | InProgress
    | Done
    | Skipped
    | Failed

    member this.key =
        match this with
        | TodoStatus.Pending -> "pending"
        | TodoStatus.InProgress -> "in_progress"
        | TodoStatus.Done -> "done"
        | TodoStatus.Skipped -> "skipped"
        | TodoStatus.Failed -> "failed"

module TodoStatus =
    let internal values =
        [
            TodoStatus.Pending
            TodoStatus.InProgress
            TodoStatus.Done
            TodoStatus.Skipped
            TodoStatus.Failed
        ]

type TodoItemSnapshot = { title: string; status: TodoStatus }

module internal TodoItemSnapshot =
    let summary (items: TodoItemSnapshot list) =
        let withStatus status =
            items |> List.filter (fun item -> item.status = status)

        let doneCount = (withStatus TodoStatus.Done).Length
        let total = items.Length
        let progress = $"%d{doneCount}/%d{total}"

        match withStatus TodoStatus.InProgress, withStatus TodoStatus.Pending with
        | active :: rest, _ ->
            let counts =
                if rest.IsEmpty then
                    progress
                else
                    progress + $" · %d{rest.Length + 1} active"

            "▸", counts, Some active.title
        | [], pending :: _ -> "○", progress, Some pending.title
        | [], [] when doneCount = total -> "✓", progress + " done", None
        | [], [] ->
            let failed = (withStatus TodoStatus.Failed).Length
            let skipped = (withStatus TodoStatus.Skipped).Length

            let counts =
                [
                    progress
                    if failed > 0 then
                        $"%d{failed} failed"
                    if skipped > 0 then
                        $"%d{skipped} skipped"
                ]
                |> String.concat " · "

            (if failed > 0 then "✗" else "–"), counts, None

[<RequireQualifiedAccess>]
type SnapshotAccess =
    | ReadOnly
    | ReadWrite

    member this.key =
        match this with
        | SnapshotAccess.ReadOnly -> "read_only"
        | SnapshotAccess.ReadWrite -> "read_write"


[<RequireQualifiedAccess>]
type SnapshotWorktreeState =
    | Creating
    | Active
    | Sealed
    | ReclaimPending
    | Reclaimed

    member this.key =
        match this with
        | SnapshotWorktreeState.Creating -> "creating"
        | SnapshotWorktreeState.Active -> "active"
        | SnapshotWorktreeState.Sealed -> "sealed"
        | SnapshotWorktreeState.ReclaimPending -> "reclaim_pending"
        | SnapshotWorktreeState.Reclaimed -> "reclaimed"


/// One Session as the host reports it: its settings, derived state, spend, and the message at its head.
/// Budgets belong to the root Session; a child charges its root.
[<RequireQualifiedAccess>]
type WorkspaceSnapshot =
    | None
    | Dir of path: string * access: SnapshotAccess
    | Worktree of
        path: string *
        worktree_id: string *
        repo_root: string *
        base_commit: string *
        state: SnapshotWorktreeState *
        diff_summary: string option *
        access: SnapshotAccess

module WorkspaceSnapshot =
    let directory =
        function
        | WorkspaceSnapshot.None -> None
        | WorkspaceSnapshot.Dir(path, _)
        | WorkspaceSnapshot.Worktree(path, _, _, _, _, _, _) -> Some path

type SessionDetail =
    {
        revision: int64
        instance: string
        session: string
        group_id: string option
        selector: string
        title: string option
        preview: string
        parent: string option
        root: string
        profile: string option
        workspace: WorkspaceSnapshot
        /// The newest message on the active path; a rewind moves it to an earlier message.
        head: string option
        state: SessionRunState
        stepping: bool
        question: QuestionSnapshot option
        todos: TodoItemSnapshot list option
        binding: BindingSnapshot
        budget_limit: int64 option
        tokens_charged: int64
        context: ContextSnapshot
    }

module SessionDetail =
    let maxTitleBytes = 4096L

    let internal matchesContinuationDirectory workdir path =
        HostFilePath.resolveRealPath path = Ok workdir

    let internal verifyContinuation workdir candidate =
        candidate
        |> Option.filter (fun (detail: SessionDetail) ->
            detail.parent.IsNone
            && detail.root = detail.session
            && detail.group_id.IsNone
            && detail.state <> SessionRunState.Closed
            && (WorkspaceSnapshot.directory detail.workspace
                |> Option.exists (matchesContinuationDirectory workdir)))
        |> ResultWorkflow.ofOption ("The selected Session is no longer open and eligible in " + workdir + ".")

type SessionSummary =
    {
        session: string
        group_id: string option
        selector: string
        title: string option
        preview: string
        parent: string option
        state: SessionRunState
        workspace: WorkspaceSnapshot
    }

module SessionSummary =
    [<Literal>]
    let maxDisplayBytes = 512

    let ofDetail (detail: SessionDetail) =
        let workspace =
            match detail.workspace with
            | WorkspaceSnapshot.Worktree(path, id, repo, commit, state, diff, access) ->
                WorkspaceSnapshot.Worktree(
                    path,
                    id,
                    repo,
                    commit,
                    state,
                    Option.map (UnicodeText.prefixUtf8Bytes 256L) diff,
                    access
                )
            | value -> value

        {
            session = detail.session
            group_id = detail.group_id
            selector = detail.selector
            title = Option.map (UnicodeText.prefixUtf8Bytes (int64 maxDisplayBytes)) detail.title
            preview = UnicodeText.prefixUtf8Bytes (int64 maxDisplayBytes) detail.preview
            parent = detail.parent
            state = detail.state
            workspace = workspace
        }

    let matchesQuery (query: string) (snapshot: SessionSummary) =
        [
            defaultArg snapshot.title ""
            snapshot.preview
            snapshot.session
            snapshot.selector
            yield! WorkspaceSnapshot.directory snapshot.workspace |> Option.toList
        ]
        |> List.exists (fun value -> value.Contains(query, StringComparison.OrdinalIgnoreCase))

/// The accepted list ordering remains stable while later Session snapshots update its display.
type SessionListEntry =
    {
        snapshot: SessionSummary
        activity: string
        priority: int64
        last_activity: int64
    }

/// The sending host can carry the compact JSON entries used to fit the page to the wire budget.
[<Sealed>]
type SessionPage internal (entries: SessionListEntry list, cursor: string option, encoded: ReadOnlyMemory<byte> option)
    =
    member _.entries = entries
    member _.cursor = cursor
    member internal _.EncodedEntries = encoded
    static member create entries cursor = SessionPage(entries, cursor, None)

    override _.Equals other =
        match other with
        | :? SessionPage as page -> entries = page.entries && cursor = page.cursor
        | _ -> false

    override _.GetHashCode() = hash (entries, cursor)

    interface IComparable with
        member _.CompareTo other =
            match other with
            | :? SessionPage as page -> compare (entries, cursor) (page.entries, page.cursor)
            | _ -> invalidArg (nameof other) "Expected a Session page."
