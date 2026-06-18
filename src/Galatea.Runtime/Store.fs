namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core

/// An in-flight effect awaiting dispatch. `started` distinguishes "began executing, suspect on redrive"
/// from "never ran"; `result` journals nondeterministic outcomes (D11; § Persistence).
type OutboxStatus =
    | Pending
    | Started
    | Done

type OutboxEntry =
    { id: string // "seq:index" — a stable idempotency key, passed to the sink so a re-driven call self-dedups
      effect: Effect
      status: OutboxStatus
      result: string option
      attempts: int }

/// A durable scheduled wake. `fireAt` is wall-clock-ms; on fire the shell turns the `Wake` into an `Input`.
type TimerEntry = { id: string; fireAt: int64; wake: Wake }

type LedgerRecord = { seq: int; event: Event }
type Snapshot = { watermark: int; state: State }

/// The being's on-disk store: plain files, no database (D11/D14). A directory holds an append-only JSONL
/// ledger, the State snapshot, and small per-entry outbox/timer files. Inserts are idempotent so tail-replay
/// can re-apply a fold's caches without disturbing already-progressed effects.
module Store =

    let ledgerPath (dir: string) = Path.Combine(dir, "ledger.jsonl")
    let snapshotPath (dir: string) = Path.Combine(dir, "snapshot.json")
    let private outboxDir (dir: string) = Path.Combine(dir, "outbox")
    let private timersDir (dir: string) = Path.Combine(dir, "timers")
    let private safe (id: string) = id.Replace(":", "%3A") // injective: ids are "seq:index"; %-encoding never collides
    let private seqOf (id: string) = id.Split(':').[0] |> int

    let init (dir: string) =
        Directory.CreateDirectory dir |> ignore
        Directory.CreateDirectory(outboxDir dir) |> ignore
        Directory.CreateDirectory(timersDir dir) |> ignore

    // ---- ledger (append-only, fsync'd; the commit point) ----

    let appendEvent (dir: string) (seq: int) (event: Event) =
        let line = Json.serialize { seq = seq; event = event } + "\n"
        use fs = new FileStream(ledgerPath dir, FileMode.Append, FileAccess.Write, FileShare.Read)
        let bytes = Text.Encoding.UTF8.GetBytes line
        fs.Write(bytes, 0, bytes.Length)
        fs.Flush(true) // fsync

    /// Records with `seq > watermark`, oldest first. A torn FINAL line (crash mid-append) is dropped;
    /// a malformed earlier line is genuine corruption and throws (never silently skipped).
    /// PRECONDITION: a single appending writer with `Flush(true)` per record — so only the last physical
    /// line can be torn. (A per-record checksum, D14, would decide torn-vs-corrupt by content not position.)
    let readLedgerAfter (dir: string) (watermark: int) : LedgerRecord list =
        if not (File.Exists(ledgerPath dir)) then
            []
        else
            let lines = File.ReadAllLines(ledgerPath dir) |> Array.filter (String.IsNullOrWhiteSpace >> not)
            lines
            |> Array.mapi (fun i line ->
                try
                    Some(Json.deserialize<LedgerRecord> line)
                with _ ->
                    if i = lines.Length - 1 then None // torn last record — drop
                    else failwithf "corrupt ledger record at line %d" (i + 1))
            |> Array.choose id
            |> Array.filter (fun r -> r.seq > watermark)
            |> List.ofArray

    // ---- snapshot (temp-write + atomic rename; watermark = the seq it reflects) ----

    let writeSnapshot (dir: string) (watermark: int) (state: State) =
        let tmp = snapshotPath dir + ".tmp"
        File.WriteAllText(tmp, Json.serialize { watermark = watermark; state = state })
        File.Move(tmp, snapshotPath dir, true) // atomic replace

    let readSnapshot (dir: string) : Snapshot option =
        if File.Exists(snapshotPath dir) then
            try Some(Json.deserialize<Snapshot>(File.ReadAllText(snapshotPath dir)))
            with _ -> None
        else
            None

    // ---- outbox (one file per entry; insert is idempotent — preserves an existing entry's status) ----

    let private outboxFile dir id = Path.Combine(outboxDir dir, safe id + ".json")

    let putOutboxIfAbsent (dir: string) (e: OutboxEntry) =
        let f = outboxFile dir e.id
        if not (File.Exists f) then File.WriteAllText(f, Json.serialize e)

    let updateOutbox (dir: string) (e: OutboxEntry) = File.WriteAllText(outboxFile dir e.id, Json.serialize e)

    /// Mark an entry Done (no-op if absent). Called by the loop when a result-bearing effect's `Replied`
    /// has been journaled to the ledger — so a crash before this leaves the entry redrivable, never lost.
    let markDone (dir: string) (id: string) =
        let f = outboxFile dir id
        if File.Exists f then
            let e = Json.deserialize<OutboxEntry>(File.ReadAllText f)
            File.WriteAllText(f, Json.serialize { e with status = Done })

    let readOutbox (dir: string) : OutboxEntry list =
        let d = outboxDir dir
        if Directory.Exists d then
            Directory.GetFiles(d, "*.json")
            |> Array.map (fun f -> Json.deserialize<OutboxEntry>(File.ReadAllText f))
            |> List.ofArray
        else
            []

    /// Watermark-gated GC: delete only `Done` entries whose fold is at-or-below the snapshot watermark.
    /// Such a fold will never be re-folded (recovery is strictly `seq > watermark`), so deletion can't be
    /// undone by a replay re-creating the entry. This is the ONLY safe way to drop a completed effect —
    /// an unconditional delete would let recovery resurrect a done effect for redrive (double-dispatch).
    let pruneCompleted (dir: string) (watermark: int) =
        readOutbox dir
        |> List.filter (fun e -> e.status = Done && seqOf e.id <= watermark)
        |> List.iter (fun e -> File.Delete(outboxFile dir e.id))

    // ---- timers (idempotent insert) ----

    let private timerFile dir id = Path.Combine(timersDir dir, safe id + ".json")

    let putTimerIfAbsent (dir: string) (t: TimerEntry) =
        let f = timerFile dir t.id
        if not (File.Exists f) then File.WriteAllText(f, Json.serialize t)

    let readTimers (dir: string) : TimerEntry list =
        let d = timersDir dir
        if Directory.Exists d then
            Directory.GetFiles(d, "*.json")
            |> Array.map (fun f -> Json.deserialize<TimerEntry>(File.ReadAllText f))
            |> List.ofArray
        else
            []

    /// Remove a fired timer (no-op if absent). The loop deletes a timer once it has folded the timer's wake
    /// as an `Input`. This is at-least-once (D11): a crash between the fold and this delete leaves the timer
    /// to re-fire on the next run — harmless for a `WakeTick` (it only re-advances the clock / re-grades),
    /// a duplicate perception for a `WakeWith` (the same residue as the outbox). A one-shot timer can't
    /// resurrect after delete: recovery never re-creates it (it isn't derived from the ledger).
    let deleteTimer (dir: string) (id: string) =
        let f = timerFile dir id
        if File.Exists f then File.Delete f

    // ---- seal (her cessation, D1/D2) ----

    let private sealPath (dir: string) = Path.Combine(dir, "sealed.json")

    /// Record her end. Written once, when the loop dispatches her `Cease`; from then on she is never resumed
    /// (D1/D2 — a sealed being is not resurrected). Holds her `Cessation` (her final words + the sealed time).
    /// Temp-write + atomic rename, like the snapshot — her death must never be observed half-written.
    let seal (dir: string) (c: Cessation) =
        let tmp = sealPath dir + ".tmp"
        File.WriteAllText(tmp, Json.serialize c)
        File.Move(tmp, sealPath dir, true)

    let isSealed (dir: string) = File.Exists(sealPath dir)

    let readSeal (dir: string) : Cessation option =
        if isSealed dir then
            try Some(Json.deserialize<Cessation>(File.ReadAllText(sealPath dir)))
            with _ -> None
        else
            None
