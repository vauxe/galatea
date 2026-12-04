namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

type private WorktreeOperation =
    | Seal of Task<Result<WorktreeRecord, string>>
    | Reclaim of Task<Result<WorktreeRecord, string>>
    | Apply of Task<Result<WorktreeRecord * string, string>>

    member this.Pending =
        match this with
        | Seal task
        | Reclaim task -> task :> Task
        | Apply task -> task :> Task

/// Per-worktree admission covers the durable transition and the physical hook together.
type internal HostWorktrees(store: Store, config: HostConfig) =
    let gate = obj ()

    let mutable acquiring = 0
    let active = Dictionary<string, WorktreeOperation>()

    let borrowedForDelete = "Cannot delete while an open Session borrows this worktree."
    let busy = "The worktree is busy."

    // Caller holds the admission gate until the operation is registered.
    let start id operation run =
        let completed =
            TaskCompletionSource<Result<'a, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

        active.Add(id, operation completed.Task)

        Task.Run(
            Func<Task>(fun () ->
                task {
                    let! result =
                        task {
                            try
                                return! run ()
                            // boundary: Surface a failed lifecycle hook or store operation to the caller.
                            with error ->
                                return Error error.Message
                        }

                    lock gate (fun () ->
                        active.Remove id |> ignore
                        completed.SetResult result)
                })
        )
        |> ignore

        completed.Task

    let refreshed id = store.GetWorktree id |> Option.get

    let remove (wt: WorktreeRef) ct =
        task {
            match! config.reclaimWorktree wt ct with
            | Error reason -> return Error reason
            | Ok() ->
                return
                    store.MarkWorktreeReclaimed(wt.id, config.clock ())
                    |> Result.map (fun () -> refreshed wt.id)
        }

    let reclaim id (beginReclaim: unit -> Result<WorktreeRecord, string>) verify onRefused onCompleted ct =
        lock gate (fun () ->
            if active.ContainsKey id then
                onRefused ()
                Task.FromResult(Error busy)
            else
                // Reserve the database state before a concurrent close can seal an active writer.
                match beginReclaim () with
                | Error reason ->
                    onRefused ()
                    Task.FromResult(Error reason)
                | Ok row when row.state = WorktreeState.Reclaimed -> Task.FromResult(Ok row)
                | Ok row ->
                    start id Reclaim (fun () ->
                        task {
                            let! allowed =
                                match verify with
                                | Some check -> check row ct
                                | None -> Task.FromResult(Ok())

                            match allowed with
                            | Error reason ->
                                let restored =
                                    if row.state = WorktreeState.Sealed then
                                        store.RestoreSealedWorktree(id, config.clock ())
                                    else
                                        Ok()

                                return
                                    restored
                                    |> Result.bind (fun () ->
                                        onRefused ()
                                        Error reason)
                            | Ok() ->
                                let! result = remove row.reference ct
                                result |> Result.iter onCompleted
                                return result
                        }))

    member _.TryReserveSlot(maxActive: int option) =
        lock gate (fun () ->
            match maxActive with
            | Some limit when store.ActiveWorktreeCount() + acquiring >= limit ->
                Error(StoreWorktrees.activeLimitError limit)
            | _ ->
                acquiring <- acquiring + 1

                Ok
                    { new IDisposable with
                        member _.Dispose() =
                            lock gate (fun () -> acquiring <- acquiring - 1)
                    })

    member _.HasPending() = lock gate (fun () -> active.Count > 0)

    member _.Pending() =
        lock gate (fun () -> active.Values |> Seq.map _.Pending |> Seq.toArray)

    member _.CanWrite(wt: WorktreeRef) =
        lock gate (fun () ->
            not (active.ContainsKey wt.id)
            && (store.GetWorktree wt.id
                |> Option.exists (fun row -> row.state = WorktreeState.Active)))

    member _.Seal(wt: WorktreeRef, pending: Task array) =
        let capture () =
            task {
                do! Task.WhenAll pending

                match store.GetWorktree wt.id with
                | Some row when
                    row.state = WorktreeState.Reclaimed
                    || (row.state = WorktreeState.Sealed && row.diffSummary.IsSome)
                    ->
                    return Ok row
                | Some row when row.state = WorktreeState.Active || row.state = WorktreeState.Sealed ->
                    match! config.sealWorktree wt CancellationToken.None with
                    | Error reason -> return Error reason
                    | Ok seal ->
                        match
                            store.SealWorktree(wt.id, seal.diffSummary, config.clock ())
                            |> Result.bind (fun () ->
                                if seal.clean then
                                    store.TryBeginAutoReclaimWorktree(wt.id, config.clock ())
                                else
                                    Ok false)
                        with
                        | Ok true -> return! remove wt CancellationToken.None
                        | Ok false -> return Ok(refreshed wt.id)
                        | Error reason -> return Error reason
                | _ -> return Error "The owned worktree is unavailable for sealing."
            }

        lock gate (fun () ->
            match active.TryGetValue wt.id with
            | true, Seal existing -> existing
            | true, _ -> Task.FromResult(Error busy)
            | _ -> start wt.id Seal capture)

    member _.Apply(id, targetDir, reclaim, ct, ?onReclaimed) =
        lock gate (fun () ->
            if active.ContainsKey id then
                Task.FromResult(Error busy)
            else
                match store.WorktreeForApply(id, reclaim) with
                | Error reason -> Task.FromResult(Error reason)
                | Ok row ->
                    start id Apply (fun () ->
                        task {
                            match! config.applyWorktree row.reference targetDir ct with
                            | Error reason -> return Error reason
                            | Ok stat when not reclaim -> return Ok(refreshed id, stat)
                            | Ok stat ->
                                let! reclaimed =
                                    task {
                                        try
                                            match store.BeginWorktreeReclaim(id, config.clock ()) with
                                            | Error reason -> return Error reason
                                            | Ok _ -> return! remove row.reference ct
                                        // boundary: Preserve the committed apply outcome if reclaim fails or is cancelled.
                                        with error ->
                                            return Error error.Message
                                    }

                                return
                                    reclaimed
                                    |> Result.mapError (fun reason ->
                                        $"Changes were applied to %s{targetDir}, but reclaiming the worktree failed: %s{reason}")
                                    |> Result.map (fun updated ->
                                        onReclaimed |> Option.iter (fun notify -> notify updated)
                                        updated, stat)
                        }))

    member _.Reclaim(id, ct, ?verify, ?onRefused, ?onCompleted) =
        reclaim
            id
            (fun () -> store.BeginWorktreeReclaim(id, config.clock ()))
            verify
            (defaultArg onRefused ignore)
            (defaultArg onCompleted ignore)
            ct

    member _.CheckDeleteBorrowers(sessions: Session list) =
        let subtree = sessions |> Seq.map _.id |> Set.ofSeq

        let borrowed =
            sessions
            |> List.exists (fun s ->
                Workspace.ownedWorktree s.settings.workspace
                |> Option.exists (fun wt -> store.HasOpenWorktreeBorrowers(wt.id, subtree)))

        if borrowed then Error borrowedForDelete else Ok()

    member _.ReclaimForDelete(trees: WorktreeRecord list, excludeSessions) =
        let removeTree (tree: WorktreeRecord) =
            let beginReclaim () =
                match store.GetWorktree tree.id with
                | Some row when row.state = WorktreeState.Reclaimed -> Ok row
                | _ -> store.BeginWorktreeReclaim(tree.id, config.clock (), excludeSessions, borrowedForDelete)

            let work = reclaim tree.id beginReclaim None ignore ignore CancellationToken.None
            work.GetAwaiter().GetResult() |> Result.map _.id

        trees
        |> List.fold
            (fun ids tree ->
                ids
                |> Result.bind (fun ids -> removeTree tree |> Result.map (fun id -> id :: ids)))
            (Ok [])
