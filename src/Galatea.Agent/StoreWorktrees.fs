namespace Galatea.Agent

open Galatea.Core
open System
open StoreSql

[<AutoOpen>]
module StoreWorktreeExtensions =
    open StoreSessions

    let private borrowerError =
        "Cannot reclaim a worktree while an open Session mounts it."

    let private checkReclaimAccess tx excluded borrowerError (row: WorktreeRecord) =
        if hasRow tx "SELECT 1 FROM worktree_apply WHERE worktree_id=@id" [ "@id", box row.id ] then
            Error "An apply is outstanding for this worktree. Inspect galatea pending-apply."
        elif
            row.ownerSession
            |> Option.bind (sessionIn tx)
            |> Option.exists (fun owner -> not owner.closed)
        then
            Error "Cannot reclaim a worktree while its owner Session is open."
        elif StoreWorktrees.hasOpenWorktreeBorrowers tx row.id excluded then
            Error borrowerError
        else
            Ok row

    type Store with
        member store.GetWorktree(id: string) =
            store.ReadTransaction(fun tx -> StoreWorktrees.get tx id)

        member store.ListWorktrees() =
            store.ReadTransaction(fun tx ->
                query tx (StoreWorktrees.select + " ORDER BY created_at,id") [] StoreWorktrees.read)

        member store.WorktreePage(after: (int64 * string) option, take: int) =
            store.ReadTransaction(fun tx ->
                let where, parameters =
                    match after with
                    | Some(at, id) ->
                        " WHERE updated_at < @at OR (updated_at = @at AND id > @id)", [ "@at", box at; "@id", box id ]
                    | None -> "", []

                query
                    tx
                    (StoreWorktrees.select + where + " ORDER BY updated_at DESC,id LIMIT @take")
                    (("@take", box take) :: parameters)
                    StoreWorktrees.read)

        member internal store.OwnedWorktrees(ids: SessionId list) =
            let owners = ids |> List.map (fun (SessionId id) -> id)

            store.ReadTransaction(fun tx ->
                query
                    tx
                    (StoreWorktrees.select
                     + " WHERE owner_session_id IN (SELECT value FROM json_each(@owners)) ORDER BY id")
                    [ "@owners", box (StoreJson.strings owners) ]
                    StoreWorktrees.read)

        member store.ActiveWorktreeCount() =
            store.ReadTransaction StoreWorktrees.activeCount

        member store.ReserveWorktree(wt: WorktreeRef, now) =
            store.WriteTransaction(fun tx ->
                let overlaps =
                    hasRow
                        tx
                        """SELECT 1 FROM sessions WHERE closed=0 AND workspace_path IS NOT NULL
                           AND workspace_overlaps(workspace_path,@path) LIMIT 1"""
                        [ "@path", box wt.path ]

                if overlaps then
                    Error "An open Session directory overlaps the managed worktree."
                else
                    StoreWorktrees.register tx wt None now)

        member store.ActivateWorktree(id, now) =
            store.WriteTransaction(fun tx ->
                StoreWorktrees.change tx id WorktreeState.Creating WorktreeState.Active None now)

        member store.SealWorktree(id, diffSummary, now) =
            store.WriteTransaction(fun tx ->
                match StoreWorktrees.get tx id with
                | Some row when
                    row.state <> WorktreeState.ReclaimPending
                    && row.state <> WorktreeState.Reclaimed
                    ->
                    StoreWorktrees.change tx id row.state WorktreeState.Sealed diffSummary now
                | _ -> Error "The worktree is unavailable for sealing.")

        member store.TryBeginAutoReclaimWorktree(id, now) =
            store.WriteTransaction(fun tx ->
                match StoreWorktrees.get tx id with
                | Some row when
                    row.state = WorktreeState.Sealed
                    && (checkReclaimAccess tx Set.empty borrowerError row |> Result.isOk)
                    ->
                    StoreWorktrees.change tx id row.state WorktreeState.ReclaimPending None now
                    |> Result.map (fun () -> true)
                | _ -> Ok false)

        member internal store.PendingApply() =
            store.ReadTransaction(fun tx ->
                query tx "SELECT claim_id,worktree_id,target FROM worktree_apply" [] (fun row ->
                    row.GetString 0, row.GetString 1, row.GetString 2)
                |> List.tryHead)

        member internal store.FinishApply(claim) =
            store.Write(fun tx -> execute tx "DELETE FROM worktree_apply WHERE claim_id=@id" [ "@id", box claim ] = 1)

        member internal store.BeginApply(id, target, reclaim) =
            store.WriteTransaction(fun tx ->
                match StoreWorktrees.get tx id with
                | Some row when row.state = WorktreeState.Sealed ->
                    let eligible =
                        if reclaim then
                            checkReclaimAccess tx Set.empty borrowerError row
                        else
                            Ok row

                    eligible
                    |> Result.bind (fun row ->
                        if hasRow tx "SELECT 1 FROM worktree_apply" [] then
                            Error "A checkout apply is outstanding. Wait for it or inspect galatea pending-apply."
                        elif StoreTasks.hasEditClaim tx || StoreTasks.hasOpaqueWriter tx then
                            Error "Cannot apply while a write is outstanding."
                        else
                            let claim = newId ()

                            execute
                                tx
                                "INSERT INTO worktree_apply(singleton,claim_id,worktree_id,target) VALUES(1,@claim,@id,@target)"
                                [ "@id", box id; "@claim", box claim; "@target", box target ]
                            |> ignore

                            Ok(row, claim))
                | _ -> Error "A sealed managed worktree is required.")

        member internal store.BeginWorktreeReclaim(id, now, excludeSessions, borrowerError) =
            store.WriteTransaction(fun tx ->
                match StoreWorktrees.get tx id with
                | None -> Error "The worktree is unavailable."
                | Some row when row.state = WorktreeState.Reclaimed -> Error "The worktree has already been reclaimed."
                | Some row when
                    row.ownerSession.IsSome
                    && (row.state = WorktreeState.Creating || row.state = WorktreeState.Active)
                    ->
                    Error "Cannot reclaim an active worktree. Close its Session first."
                | Some row ->
                    checkReclaimAccess tx excludeSessions borrowerError row
                    |> Result.bind (fun row ->
                        StoreWorktrees.change tx id row.state WorktreeState.ReclaimPending None now
                        |> Result.map (fun () -> row)))

        member this.BeginWorktreeReclaim(id, now) =
            this.BeginWorktreeReclaim(id, now, Set.empty, borrowerError)

        member store.RestoreSealedWorktree(id: string, now: DateTimeOffset) =
            store.WriteTransaction(fun tx ->
                match StoreWorktrees.get tx id with
                | Some row ->
                    StoreWorktrees.change tx id WorktreeState.ReclaimPending WorktreeState.Sealed row.diffSummary now
                | None -> Error "The worktree is unavailable.")

        member store.MarkWorktreeReclaimed(id, now) =
            store.WriteTransaction(fun tx ->
                StoreWorktrees.change tx id WorktreeState.ReclaimPending WorktreeState.Reclaimed None now)

        member store.OpenWorktreeBorrowerCount(id, ?excludeSessions) =
            store.ReadTransaction(fun tx ->
                StoreWorktrees.openBorrowers tx id (defaultArg excludeSessions Set.empty)
                |> List.length)

        member store.MarkUnclaimedWorktreeForReclaim(id, now) =
            store.WriteTransaction(fun tx ->
                match StoreWorktrees.get tx id with
                | Some wt when
                    wt.ownerSession.IsNone
                    && (wt.state = WorktreeState.Creating
                        || wt.state = WorktreeState.Active
                        || wt.state = WorktreeState.Sealed)
                    && not (StoreWorktrees.hasOpenWorktreeBorrowers tx id Set.empty)
                    ->
                    StoreWorktrees.change tx id wt.state WorktreeState.ReclaimPending None now
                | _ -> Error "An unclaimed worktree with no open borrowers is required.")

        member store.RemoveReclaimedWorktree(id) =
            store.Write(fun tx -> StoreWorktrees.removeUnowned tx id)
