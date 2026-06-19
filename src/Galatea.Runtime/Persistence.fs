namespace Galatea.Runtime

open System.Threading.Tasks
open Galatea.Core

/// Commit + recovery. The ledger append is the single commit point; because `decide` is pure, every other
/// artifact (snapshot, Memory write, outbox) is a deterministic function of the folded event — so a crash is
/// repaired by re-folding the ledger tail and re-applying its caches idempotently. No DB transaction needed.
module Persistence =

    /// Apply a fold's effects to the durable caches (idempotent): `Remember` → Memory (committed with the fold),
    /// every other effect → the outbox. Does NOT append the ledger or write the snapshot — the caller frames those.
    let private applyCaches (dir: string) (memory: Memory) (seq: int) (effs: Effect list) : Task<unit> =
        task {
            for (i, eff) in List.indexed effs do
                let id = sprintf "%d:%d" seq i
                match eff with
                | Remember m -> do! memory.remember id m // seq-derived write-id → replay overwrites, never duplicates
                | eff -> Store.putOutboxIfAbsent dir { id = id; effect = eff; status = OutboxStatus.Pending }
        }

    /// Commit one fold: append the event (the commit point); apply caches; write the snapshot LAST — so a crash
    /// between append and snapshot leaves the watermark behind the event, and tail-replay repairs it.
    let commit (dir: string) (memory: Memory) (watermark: int) (ev: Event) (state': State) (effs: Effect list) : Task<int> =
        task {
            let seq = watermark + 1
            Store.appendEvent dir seq ev
            do! applyCaches dir memory seq effs
            Store.writeSnapshot dir seq state'
            return seq
        }

    /// Recover after a (re)start: load the latest snapshot (or genesis), re-fold the ledger tail strictly past
    /// its watermark (re-applying caches idempotently, so a not-yet-snapshotted commit is repaired), re-anchor
    /// the snapshot, return `(watermark, state)`. Never a from-zero replay (that would un-forget). A sealed being
    /// is refused before recover runs (the app checks `Store.isSealed`), so this only runs for a living being.
    let recover (dir: string) (memory: Memory) (genesis: unit -> State) : Task<int * State> =
        task {
            let watermark0, state0 =
                match Store.readSnapshot dir with
                | Some s -> s.watermark, s.state
                | None -> 0, genesis ()

            let tail = Store.readLedgerAfter dir watermark0
            let mutable state = state0
            let mutable wm = watermark0

            for r in tail do
                let state', effs = Decide.decide state r.event
                do! applyCaches dir memory r.seq effs
                state <- state'
                wm <- r.seq

            if not (List.isEmpty tail) then
                Store.writeSnapshot dir wm state // re-anchor so the next recovery starts here

            return wm, state
        }
