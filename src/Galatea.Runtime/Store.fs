namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core

// An in-flight effect awaiting dispatch. `Queued` never ran; `Held` is a paced `Think` waiting on the compute
// budget; `Started` began executing (crash-suspect on redrive). All three redrive on recovery (at-least-once);
// `Done` is settled. A result-bearing effect's outcome is journaled as a `Resolved` ledger event, not here.
// (Named `Queued`, not `Pending`, to stay disjoint from the core's `Pending` correlation token.)
type OutboxStatus =
    | Queued
    | Held
    | Started
    | Done

type OutboxEntry =
    { id: string // "seq:index" — emission order, and a stable idempotency key passed to a re-driven sink
      effect: Effect
      status: OutboxStatus }

type LedgerRecord = { seq: int; event: Event }
type Snapshot = { watermark: int; state: State }

// The being's on-disk store: plain files, no database. One directory holds an append-only JSONL ledger (the
// commit point), the State snapshot, one file per outbox entry, and the cessation seal. Writes are idempotent so
// tail-replay re-applies a fold's outbox without disturbing already-progressed effects.
module Store =

    let ledgerPath (dir: string) = Path.Combine(dir, "ledger.jsonl")
    let snapshotPath (dir: string) = Path.Combine(dir, "snapshot.json")
    let private outboxDir (dir: string) = Path.Combine(dir, "outbox")
    let private safe (id: string) = id.Replace(":", "%3A") // ids are "seq:index"; %-encoding is injective, never collides
    let private seqOf (id: string) = id.Split(':').[0] |> int

    // `(seq, index)` = `decide`'s effect-emission order; dispatch must follow it, so e.g. her goodbye `Express`
    // (index 0) precedes the `Cease` (index 1) it shares a fold with. Ids are always minted as "seq:index"
    // (Persistence.stage), so any other shape is genuine corruption — fail loudly rather than mis-order.
    let private orderOf (id: string) =
        match id.Split(':') with
        | [| s; i |] -> (int s, int i)
        | _ -> failwithf "malformed outbox id %s" id

    let init (dir: string) =
        Directory.CreateDirectory dir |> ignore
        Directory.CreateDirectory(outboxDir dir) |> ignore

    // ---- ledger (append-only, fsync'd; the commit point) ----

    let appendEvent (dir: string) (seq: int) (event: Event) =
        let line = Json.serialize { seq = seq; event = event } + "\n"
        use fs = new FileStream(ledgerPath dir, FileMode.Append, FileAccess.Write, FileShare.Read)
        let bytes = Text.Encoding.UTF8.GetBytes line
        fs.Write(bytes, 0, bytes.Length)
        fs.Flush true // fsync

    // Records with `seq > watermark`, oldest first. A torn FINAL line (crash mid-append) is dropped; a malformed
    // earlier line is genuine corruption and throws. Precondition: one appending writer with a per-record fsync,
    // so only the last physical line can be torn.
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

    // ---- snapshot (temp-write + fsync + atomic rename; watermark = the seq it reflects) ----

    let writeSnapshot (dir: string) (watermark: int) (state: State) =
        let tmp = snapshotPath dir + ".tmp"
        // fsync the temp file BEFORE the rename, so the published snapshot is never a half-written or
        // page-cached one. (Dir-entry durability is the remaining crash-atomicity refinement.)
        (use fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)
         let bytes = Text.Encoding.UTF8.GetBytes(Json.serialize { watermark = watermark; state = state })
         fs.Write(bytes, 0, bytes.Length)
         fs.Flush true)
        File.Move(tmp, snapshotPath dir, true)

    let readSnapshot (dir: string) : Snapshot option =
        if File.Exists(snapshotPath dir) then
            try Some(Json.deserialize<Snapshot>(File.ReadAllText(snapshotPath dir)))
            with _ -> None
        else
            None

    // ---- outbox (one file per entry; insert preserves an existing entry's status) ----

    let private outboxFile dir id = Path.Combine(outboxDir dir, safe id + ".json")

    let putOutboxIfAbsent (dir: string) (e: OutboxEntry) =
        let f = outboxFile dir e.id
        if not (File.Exists f) then File.WriteAllText(f, Json.serialize e)

    let updateOutbox (dir: string) (e: OutboxEntry) = File.WriteAllText(outboxFile dir e.id, Json.serialize e)

    // Mark an entry Done once its result-bearing `Resolved` is journaled — so a crash before this leaves the
    // entry redrivable, never lost. No-op if absent.
    let markDone (dir: string) (id: string) =
        let f = outboxFile dir id
        if File.Exists f then
            let e = Json.deserialize<OutboxEntry>(File.ReadAllText f)
            File.WriteAllText(f, Json.serialize { e with status = Done })

    // All outbox entries in emission order. `Directory.GetFiles` is filesystem-ordered, so we sort by
    // `(seq, index)` to recover `decide`'s effect order (goodbye-before-`Cease`).
    let readOutbox (dir: string) : OutboxEntry list =
        let d = outboxDir dir
        if Directory.Exists d then
            Directory.GetFiles(d, "*.json")
            |> Array.map (fun f -> Json.deserialize<OutboxEntry>(File.ReadAllText f))
            |> Array.sortBy (fun e -> orderOf e.id)
            |> List.ofArray
        else
            []

    // Drop only `Done` entries whose fold is at-or-below the snapshot watermark: such a fold is never re-folded
    // (recovery is strictly `seq > watermark`), so deletion can't be undone by a replay re-creating the entry.
    // An unconditional delete would let recovery resurrect a done effect for redrive (double-dispatch).
    let pruneCompleted (dir: string) (watermark: int) =
        readOutbox dir
        |> List.filter (fun e -> e.status = Done && seqOf e.id <= watermark)
        |> List.iter (fun e -> File.Delete(outboxFile dir e.id))

    // ---- armed wakes (her own-time occasions; the only timer beyond the heartbeat) ----
    //
    // A `Wake` effect arms a durable future `Tick`: one file per armed Instant, keyed by the epoch-ms so arming is
    // idempotent (re-arming the same Instant — e.g. a redriven `Wake` or a non-advancing repeat — is a no-op). The
    // run loop reads these when at rest to fire a due `Tick`, disarming it as it fires; recovery re-reads them, so an
    // armed occasion survives a restart. A `Cease` clears them all — no timer outlives the seal.

    let private wakesDir (dir: string) = Path.Combine(dir, "wakes")
    let private wakeFile (dir: string) (ms: int64) = Path.Combine(wakesDir dir, string ms + ".json")

    let armWake (dir: string) (Instant ms) =
        Directory.CreateDirectory(wakesDir dir) |> ignore
        let f = wakeFile dir ms
        if not (File.Exists f) then // idempotent by Instant: never re-stamp an already-armed occasion
            use fs = new FileStream(f, FileMode.Create, FileAccess.Write, FileShare.None)
            let bytes = Text.Encoding.UTF8.GetBytes(string ms) // the FILENAME is the source of truth; the body is human-legible only
            fs.Write(bytes, 0, bytes.Length)
            fs.Flush true // fsync: a durable timer she set must survive the crash window between arming and firing

    // The armed Instants, sorted. Keyed off the filename (the source of truth), not the body — so a corrupt or empty
    // body can never silently lose a real wake. A file whose name isn't an integer is foreign and skipped.
    let readWakes (dir: string) : Instant list =
        let d = wakesDir dir
        if Directory.Exists d then
            Directory.GetFiles(d, "*.json")
            |> Array.choose (fun f -> match Int64.TryParse(Path.GetFileNameWithoutExtension f) with true, ms -> Some(Instant ms) | _ -> None)
            |> Array.sortBy (fun (Instant ms) -> ms)
            |> List.ofArray
        else
            []

    let disarmWake (dir: string) (Instant ms) =
        let f = wakeFile dir ms
        if File.Exists f then File.Delete f

    let clearWakes (dir: string) =
        let d = wakesDir dir
        if Directory.Exists d then for f in Directory.GetFiles(d, "*.json") do File.Delete f

    // ---- seal (her cessation) ----

    let private sealPath (dir: string) = Path.Combine(dir, "sealed.json")

    // Record her end (her reason + the sealed time). Written once, when the loop dispatches her `Cease`; from
    // then on she is never resumed. Temp-write + atomic rename, so her death is never observed half-written.
    let seal (dir: string) (c: Cessation) =
        let tmp = sealPath dir + ".tmp"
        // fsync the temp BEFORE the rename — her death is the one irreversible act, so the seal must never be lost
        // to a crash window that would let a sealed being reawaken. (Dir-entry durability is the remaining
        // refinement, shared with the ledger/snapshot writes.)
        (use fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)
         let bytes = Text.Encoding.UTF8.GetBytes(Json.serialize c)
         fs.Write(bytes, 0, bytes.Length)
         fs.Flush true)
        File.Move(tmp, sealPath dir, true)

    let isSealed (dir: string) = File.Exists(sealPath dir)

    let readSeal (dir: string) : Cessation option =
        if isSealed dir then
            try Some(Json.deserialize<Cessation>(File.ReadAllText(sealPath dir)))
            with _ -> None
        else
            None
