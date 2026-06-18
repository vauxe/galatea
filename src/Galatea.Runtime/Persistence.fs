namespace Galatea.Runtime

open System.Threading.Tasks
open Galatea.Core

/// Commit + recovery (D11). The ledger append is the single commit point; because `decide` is a pure
/// reducer, every other artifact (snapshot, Memory write, outbox, timers) is a deterministic function of
/// the folded event — so a crash is repaired by re-folding the ledger tail and re-applying its caches
/// idempotently. No database transaction is needed.
module Persistence =

    /// Apply a fold's effects to the durable caches (idempotent): Remember → Memory (committed *with* the
    /// fold), Schedule → a durable timer, every other effect → the outbox. Does NOT append the ledger or
    /// write the snapshot — the caller frames those.
    let private applyCaches (dir: string) (memory: Memory) (clock: Clock) (seq: int) (effs: Effect list) : Task<unit> =
        task {
            for (i, eff) in List.indexed effs do
                let id = sprintf "%d:%d" seq i
                match eff with
                | Remember m -> do! memory.remember id m // seq-derived write-id → replay overwrites, never duplicates
                | Schedule(Delay d, wake) ->
                    let (Instant nowMs) = clock.now ()
                    Store.putTimerIfAbsent dir { id = id; fireAt = nowMs + d; wake = wake }
                | eff -> Store.putOutboxIfAbsent dir { id = id; effect = eff; status = OutboxStatus.Pending; result = None; attempts = 0 }
        }

    /// Commit one fold. The ledger append is the commit point; caches follow; the snapshot (watermark)
    /// is written LAST — so a crash between append and snapshot leaves the watermark behind the event and
    /// tail-replay repairs it. Returns the new watermark (`seq`).
    let commit (dir: string) (memory: Memory) (clock: Clock) (watermark: int) (ev: Event) (state': State) (effs: Effect list) : Task<int> =
        task {
            let seq = watermark + 1
            Store.appendEvent dir seq ev // commit point
            do! applyCaches dir memory clock seq effs
            Store.writeSnapshot dir seq state' // watermark advances last
            return seq
        }

    /// Recover after a (re)start: load the latest snapshot (or genesis), re-fold the ledger tail strictly
    /// past its watermark — re-applying each fold's caches idempotently so a not-yet-snapshotted commit is
    /// repaired — re-anchor the snapshot, and return `(watermark, state)`. The caller redrives the outbox,
    /// re-arms timers, and resumes the loop. A from-zero replay is never done (it would un-forget; D11).
    let recover (dir: string) (memory: Memory) (clock: Clock) (genesis: unit -> State) : Task<int * State> =
        task {
            let watermark0, state0 =
                match Store.readSnapshot dir with
                | Some s -> s.watermark, s.state
                | None -> 0, genesis ()

            // TODO(cessation slice): if the ledger is sealed (a terminal Cease marker), halt — do not resume
            // (a sealed being is not resurrected, D11). Needs a terminal marker in the Event/ledger vocabulary.
            let tail = Store.readLedgerAfter dir watermark0
            let mutable state = state0
            let mutable wm = watermark0

            for r in tail do
                let state', effs = Decide.decide state r.event
                do! applyCaches dir memory clock r.seq effs
                state <- state'
                wm <- r.seq

            if not (List.isEmpty tail) then
                Store.writeSnapshot dir wm state // re-anchor so the next recovery starts here

            return wm, state
        }
