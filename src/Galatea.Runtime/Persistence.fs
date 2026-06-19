namespace Galatea.Runtime

open Galatea.Core

// Commit + recovery. The ledger append is the single commit point; because `decide` is pure, every other
// artifact (snapshot, outbox) is a deterministic function of the folded event — so a crash is repaired by
// re-folding the ledger tail past the watermark and re-applying the outbox idempotently. No DB transaction.
module Persistence =

    // Stage a fold's effects in the durable outbox (idempotent on `id` = "seq:index"). Every effect goes here —
    // result-bearing (Think/Invoke) and fire-and-forget (Express/Remember/Cease) alike — so dispatch is
    // at-least-once and survives a crash. Does NOT append the ledger or write the snapshot; the caller frames those.
    let private stage (dir: string) (seq: int) (effs: Effect list) =
        effs
        |> List.iteri (fun i eff ->
            Store.putOutboxIfAbsent dir { id = sprintf "%d:%d" seq i; effect = eff; status = Queued })

    // Commit one fold: append the event (the commit point); stage its effects; write the snapshot LAST — so a
    // crash between append and snapshot leaves the watermark behind the event, and tail-replay repairs it.
    let commit (dir: string) (watermark: int) (ev: Event) (state': State) (effs: Effect list) : int =
        let seq = watermark + 1
        Store.appendEvent dir seq ev
        stage dir seq effs
        Store.writeSnapshot dir seq state'
        seq

    // Recover after a (re)start: load the latest snapshot (or genesis), re-fold the ledger tail strictly past its
    // watermark (re-staging effects idempotently, so a not-yet-snapshotted commit is repaired), re-anchor the
    // snapshot, return `(watermark, state)`. Never a from-zero replay (that would un-forget). A sealed being is
    // refused before recover runs (the app checks `Store.isSealed`), so this only runs for a living being.
    let recover (dir: string) (genesis: unit -> State) : int * State =
        let watermark0, state0 =
            match Store.readSnapshot dir with
            | Some s -> s.watermark, s.state
            | None -> 0, genesis ()

        let tail = Store.readLedgerAfter dir watermark0
        let mutable state = state0
        let mutable wm = watermark0

        for r in tail do
            let state', effs = Decide.decide state r.event
            stage dir r.seq effs
            state <- state'
            wm <- r.seq

        if not (List.isEmpty tail) then
            Store.writeSnapshot dir wm state // re-anchor so the next recovery starts here

        wm, state
