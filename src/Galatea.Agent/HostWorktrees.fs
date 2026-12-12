namespace Galatea.Agent

open Galatea.Core
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

[<NoComparison>]
type private WorktreeOperation =
    | Checkout
    | Seal of Task<Result<WorktreeRecord, string>>
    | Exclusive of Task

/// Per-worktree admission covers the durable transition and the physical hook together.
type internal HostWorktrees(store: Store, config: HostConfig, coordinator: SessionCoordinator) =
    let owner = coordinator.Owner

    let acquiring = HashSet<TaskCompletionSource<unit>>()
    let active = Dictionary<string, WorktreeOperation>()
    let mutable checkoutReservations = 0

    let borrowedForDelete = "Cannot delete while an open Session borrows this worktree."
    let busy = "The worktree is busy."

    // Caller holds the admission gate until the operation is registered.
    let start id operation run =
        let completed = TaskSignal.create<Result<'a, string>>()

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

                    owner.Settle(fun () ->
                        active.Remove id |> ignore
                        completed.SetResult result)
                })
        )
        |> ignore

        completed.Task

    let refreshed id = store.GetWorktree id |> Option.get

    // The operation gate covers both the capacity check and the conversion to a durable Creating row.
    let reserveCheckout onRegistered =
        coordinator.Run(fun () ->
            let limit = config.worktrees.maxActive

            if store.ActiveWorktreeCount() + checkoutReservations >= limit then
                Error(StoreWorktrees.activeLimitError limit)
            else
                checkoutReservations <- checkoutReservations + 1
                let mutable reserved = true

                let release () =
                    if reserved then
                        reserved <- false
                        checkoutReservations <- checkoutReservations - 1

                let register (tree: WorktreeRef, now) =
                    coordinator.Run(fun () ->
                        if not reserved then
                            Error "The worktree checkout slot has already been released."
                        elif not (owner.ReadOrChange(fun () -> active.TryAdd(tree.id, Checkout))) then
                            Error busy
                        else
                            try
                                store.ReserveWorktree(tree, now)
                                |> Result.map (fun () ->
                                    onRegistered tree.id
                                    release ())
                            finally
                                if reserved then
                                    owner.Settle(fun () -> active.Remove tree.id |> ignore))

                Ok(new WorktreeCheckout(register, fun () -> coordinator.Run release)))

    let remove (wt: WorktreeRef) ct =
        task {
            match! config.worktrees.reclaim wt ct with
            | Error reason -> return Error reason
            | Ok() ->
                return
                    store.MarkWorktreeReclaimed(wt.id, config.clock ())
                    |> Result.map (fun () -> refreshed wt.id)
        }

    let reclaim id (beginReclaim: unit -> Result<WorktreeRecord, string>) verify onRefused onCompleted ct =
        let run () =
            task {
                match beginReclaim () with
                | Error reason ->
                    onRefused ()
                    return Error reason
                | Ok row when row.state = WorktreeState.Reclaimed -> return Ok row
                | Ok row ->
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

                        result |> Result.iter (onCompleted)

                        return result
            }

        let admitted =
            owner.ReadOrChange(fun () ->
                if active.ContainsKey id then
                    None
                else
                    Some(start id (fun task -> Exclusive task) run))

        match admitted with
        | Some work -> work
        | None ->
            onRefused ()
            Task.FromResult(Error busy)

    member _.WithCheckout(session, directory, ct: CancellationToken, finish) =
        task {
            ct.ThrowIfCancellationRequested()

            let settled = TaskSignal.create<unit>()
            let mutable registered = None

            owner.ReadOrChange(fun () -> acquiring.Add settled |> ignore)

            try
                match reserveCheckout (fun id -> registered <- Some id) with
                | Error reason -> return Error reason
                | Ok slot ->
                    use _slot = slot
                    do! Task.Yield()
                    ct.ThrowIfCancellationRequested()

                    match! config.worktrees.acquire session directory slot ct with
                    | Error reason -> return Error reason
                    | Ok wt -> return! finish wt ct
            finally
                owner.Settle(fun () ->
                    registered |> Option.iter (active.Remove >> ignore)
                    acquiring.Remove settled |> ignore
                    settled.SetResult())
        }

    member this.Acquire(session, directory, ct) =
        this.WithCheckout(session, directory, ct, fun wt _ -> Task.FromResult(Ok wt))

    member _.HasPending() =
        owner.ReadOrChange(fun () -> active.Count > 0 || acquiring.Count > 0)

    member _.Pending() =
        owner.ReadOrChange(fun () ->
            [|
                for work in active.Values do
                    match work with
                    // Checkout tasks are tracked in acquiring before a worktree ID exists.
                    | Checkout -> ()
                    | Seal task -> yield task :> Task
                    | Exclusive task -> yield task
                for slot in acquiring -> slot.Task :> Task
            |])

    member _.CanWrite(wt: WorktreeRef) =
        // Root creation prepares instructions and can launch a turn before checkout admission releases.
        owner.ReadOrChange(fun () ->
            match active.TryGetValue wt.id with
            | false, _
            | true, Checkout -> true
            | _ -> false)
        && (store.GetWorktree wt.id
            |> Option.exists (fun record -> record.state = WorktreeState.Active))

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
                    match! config.worktrees.seal wt CancellationToken.None with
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

        owner.ReadOrChange(fun () ->
            match active.TryGetValue wt.id with
            | true, Seal existing -> existing
            | true, _ -> Task.FromResult(Error busy)
            | _ -> start wt.id Seal capture)

    member _.Apply(id, targetDir, reclaim, ct, ?onReclaimed) =
        let run () =
            task {
                match store.BeginApply(id, targetDir, reclaim) with
                | Error reason -> return Error reason
                | Ok(row, claim) ->
                    // A crash or an unexpected adapter exception leaves the writer fenced for inspection.
                    let! result =
                        task {
                            try
                                return! config.worktrees.apply row.reference targetDir ct
                            with :? OperationCanceledException when ct.IsCancellationRequested ->
                                // The Git adapter accepts cancellation only before its mutating command.
                                return Error "Worktree apply was cancelled."
                        }

                    if not (store.FinishApply claim) then
                        invalidOp "Lost the checkout apply claim."

                    match result with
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
            }

        owner.ReadOrChange(fun () ->
            if active.ContainsKey id then
                Task.FromResult(Error busy)
            else
                start id (fun task -> Exclusive task) run)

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
                |> Option.exists (fun wt -> store.OpenWorktreeBorrowerCount(wt.id, subtree) > 0))

        if borrowed then Error borrowedForDelete else Ok()

    member _.ReclaimForDelete(trees: WorktreeRecord list, excludeSessions, cancellation) =
        let rec remove ids remaining =
            task {
                match remaining with
                | [] -> return Ok ids
                | (tree: WorktreeRecord) :: rest ->
                    let beginReclaim () =
                        match store.GetWorktree tree.id with
                        | Some row when row.state = WorktreeState.Reclaimed -> Ok row
                        | _ -> store.BeginWorktreeReclaim(tree.id, config.clock (), excludeSessions, borrowedForDelete)

                    match! reclaim tree.id beginReclaim None ignore ignore cancellation with
                    | Error reason -> return Error reason
                    | Ok row -> return! remove (row.id :: ids) rest
            }

        remove [] trees
