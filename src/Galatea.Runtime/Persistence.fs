namespace Galatea.Runtime

open Galatea.Core

// Commit + recovery. The normal commit path records the event, stages its effects, and advances the snapshot in one
// SQLite transaction. Because `decide` is pure, recovery can still repair an older or externally interrupted store by
// re-folding the event tail past the watermark and re-applying the outbox idempotently.
module Persistence =

    // Stage a fold's effects in the durable outbox (idempotent on `id` = "seq:index"). Every effect goes here —
    // both Think and Invoke, the only two — so dispatch is at-least-once and survives a crash. Does NOT append
    // the ledger or write the snapshot; the caller frames those.
    let private stage (dir: string) (seq: int) (effs: Effect list) =
        effs
        |> List.iteri (fun i eff ->
            Store.putOutboxIfAbsent dir { id = sprintf "%d:%d" seq i; effect = eff; status = Queued })

    // Commit one fold: event + emitted outbox entries + snapshot watermark move together.
    let commit (dir: string) (watermark: int) (ts: int64) (ev: Event) (state': State) (effs: Effect list) : int =
        let seq = watermark + 1
        Store.commitFold dir seq ts ev state' effs
        seq

    // Recover after a (re)start: load the latest snapshot (or genesis), re-fold the ledger tail strictly past its
    // watermark (re-staging effects idempotently, so a not-yet-snapshotted commit is repaired), re-anchor the
    // snapshot, return `(watermark, state)`. Never a from-zero replay (that would un-forget).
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
