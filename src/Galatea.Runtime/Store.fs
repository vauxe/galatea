namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core

/// An in-flight effect awaiting dispatch. `Started` distinguishes "began executing, suspect on redrive"
/// from "never ran" (`Pending`); both are re-dispatched on recovery (at-least-once). The effect's *result*
/// is journaled as a `Replied` ledger event, not on the entry (D11; § Persistence).
type OutboxStatus =
    | Pending
    | Started
    | Done

type OutboxEntry =
    { id: string // "seq:index" — a stable idempotency key, passed to the sink so a re-driven call self-dedups
      effect: Effect
      status: OutboxStatus }

type LedgerRecord = { seq: int; event: Event }
type Snapshot = { watermark: int; state: State }

/// The being's on-disk store: plain files, no database (D11/D14). A directory holds an append-only JSONL
/// ledger, the State snapshot, and small per-entry outbox files. Inserts are idempotent so tail-replay
/// can re-apply a fold's caches without disturbing already-progressed effects.
module Store =

    let ledgerPath (dir: string) = Path.Combine(dir, "ledger.jsonl")
    let snapshotPath (dir: string) = Path.Combine(dir, "snapshot.json")
    let private outboxDir (dir: string) = Path.Combine(dir, "outbox")
    let private safe (id: string) = id.Replace(":", "%3A") // injective: ids are "seq:index"; %-encoding never collides
    let private seqOf (id: string) = id.Split(':').[0] |> int
    /// `(seq, index)` order = `decide`'s effect-emission order (the contract, ARCH inv 9): lower seq is an
    /// earlier fold, lower index an earlier effect within the fold. Dispatch must follow this, so e.g. her
    /// goodbye `Express` (index 0) precedes the `Cease` (index 1) it shares a fold with (ARCH inv 13).
    let private orderOf (id: string) =
        match id.Split(':') with
        | [| s; i |] -> (int s, int i)
        | _ -> (seqOf id, 0)

    let init (dir: string) =
        Directory.CreateDirectory dir |> ignore
        Directory.CreateDirectory(outboxDir dir) |> ignore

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
        // fsync the temp file BEFORE the atomic rename, so a persisted snapshot is never a half-written or
        // page-cached one — the rename publishes only durable bytes. (Dir-entry durability is the remaining
        // crash-atomicity refinement, IMPLEMENTATION § Persistence.)
        (use fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)
         let bytes = Text.Encoding.UTF8.GetBytes(Json.serialize { watermark = watermark; state = state })
         fs.Write(bytes, 0, bytes.Length)
         fs.Flush true)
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

    /// All outbox entries in **emission order** — `Directory.GetFiles` is filesystem-ordered, so we sort by
    /// `(seq, index)` to recover `decide`'s effect order (the dispatch contract; goodbye-before-`Cease`).
    let readOutbox (dir: string) : OutboxEntry list =
        let d = outboxDir dir
        if Directory.Exists d then
            Directory.GetFiles(d, "*.json")
            |> Array.map (fun f -> Json.deserialize<OutboxEntry>(File.ReadAllText f))
            |> Array.sortBy (fun e -> orderOf e.id)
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
