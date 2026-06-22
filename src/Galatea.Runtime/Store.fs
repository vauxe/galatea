namespace Galatea.Runtime

open System
open System.IO
open System.Text.Json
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

type LedgerRecord = { seq: int; ts: int64; event: Event } // ts = epoch-ms the event was committed (0 for a pre-ts record)
type Snapshot = { watermark: int; state: State }

// The being's on-disk store: plain files, no database. One directory holds an append-only JSONL ledger (the
// commit point), the State snapshot, one file per outbox entry, and her armed wakes. Writes are idempotent so
// tail-replay re-applies a fold's outbox without disturbing already-progressed effects.
module Store =

    let ledgerPath (dir: string) = Path.Combine(dir, "ledger.jsonl")
    let snapshotPath (dir: string) = Path.Combine(dir, "snapshot.json")
    let private outboxDir (dir: string) = Path.Combine(dir, "outbox")
    let private safe (id: string) = id.Replace(":", "%3A") // ids are "seq:index"; %-encoding is injective, never collides
    let private seqOf (id: string) = id.Split(':').[0] |> int

    // `(seq, index)` = `decide`'s effect-emission order; dispatch must follow it, so e.g. an `Express` (index 0)
    // precedes a `Wake` (index 1) it shares a fold with. Ids are always minted as "seq:index"
    // (Persistence.stage), so any other shape is genuine corruption — fail loudly rather than mis-order.
    let private orderOf (id: string) =
        match id.Split(':') with
        | [| s; i |] -> (int s, int i)
        | _ -> failwithf "malformed outbox id %s" id

    let init (dir: string) =
        Directory.CreateDirectory dir |> ignore
        Directory.CreateDirectory(outboxDir dir) |> ignore

    // ---- store lock: one process per store (single-writer safety) ----
    //
    // Hold an exclusive OS handle on <dir>/lock for the process's life; a second process on the same store gets None
    // and must refuse to run. The OS releases the handle on exit OR crash, so there is no stale-lock problem. Caller
    // keeps the returned handle alive (a dropped/GC'd handle would release the lock).
    let acquireLock (dir: string) : IDisposable option =
        Directory.CreateDirectory dir |> ignore
        try
            Some(new FileStream(Path.Combine(dir, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) :> IDisposable)
        with _ ->
            None

    // ---- ledger (append-only, fsync'd; the commit point) ----

    let appendEvent (dir: string) (seq: int) (ts: int64) (event: Event) =
        let line = Json.serialize { seq = seq; ts = ts; event = event } + "\n"
        use fs = new FileStream(ledgerPath dir, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)
        // If the previous append was torn (a crash before its trailing newline flushed), its bytes carry no record
        // separator. Write one first, so this committed record can never FUSE onto the torn debris — the debris then
        // stands as its own incomplete-JSON line, which readLedgerAfter drops, while this record stays whole and safe.
        if fs.Length > 0L then
            fs.Seek(-1L, SeekOrigin.End) |> ignore
            if fs.ReadByte() <> int '\n' then fs.WriteByte(byte '\n')
        fs.Seek(0L, SeekOrigin.End) |> ignore
        let bytes = Text.Encoding.UTF8.GetBytes line
        fs.Write(bytes, 0, bytes.Length)
        fs.Flush true // fsync

    // Records with `seq > watermark`, oldest first. Tolerant of schema evolution: a pre-`ts` record (no ts field)
    // folds with ts = 0, and a pre-P2 Cadence is handled by the Json converter — so a being that lived under an
    // older format still recovers (the event-schema-versioning Honest limit). A torn FINAL line (incomplete JSON
    // from a crash mid-append) is dropped; a COMPLETE but unparseable line is genuine corruption / an unknown future
    // schema and FAILS LOUDLY — never silently dropped, which would lose a committed turn. (A committed record is
    // always complete, fsync'd, valid JSON; only a torn partial write is incomplete JSON — so incomplete-JSON debris
    // is dropped wherever it sits, while complete-JSON-but-unparseable stays loud.)
    let readLedgerAfter (dir: string) (watermark: int) : LedgerRecord list =
        if not (File.Exists(ledgerPath dir)) then
            []
        else
            let isCompleteJson (line: string) = try (JsonDocument.Parse line |> ignore; true) with _ -> false
            let tryParse (line: string) : LedgerRecord option =
                try
                    Some(Json.deserialize<LedgerRecord> line)
                with _ ->
                    try // a pre-ts record: {seq, event} with no `ts` → ts = 0 (the Cadence converter handles old events)
                        use d = JsonDocument.Parse line
                        let root = d.RootElement
                        Some
                            { seq = root.GetProperty("seq").GetInt32()
                              ts = 0L
                              event = Json.deserialize<Event>(root.GetProperty("event").GetRawText()) }
                    with _ ->
                        None
            // carry each line's ORIGINAL 1-based file position before dropping blanks, so a loud-corruption error points
            // at the true ledger.jsonl line an operator must inspect (blank debris earlier in the file would shift it).
            let lines =
                File.ReadAllLines(ledgerPath dir)
                |> Array.mapi (fun i line -> i + 1, line)
                |> Array.filter (fun (_, line) -> not (String.IsNullOrWhiteSpace line))
            lines
            |> Array.map (fun (lineNo, line) ->
                match tryParse line with
                | Some r -> Some r
                | None ->
                    if not (isCompleteJson line) then None // torn (incomplete JSON) debris from a crashed append — drop, wherever it sits
                    else failwithf "unreadable ledger record at line %d (complete but unparseable — corruption or an unknown schema)" lineNo)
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
            // A present snapshot that won't parse is genuine CORRUPTION, never first-boot: writeSnapshot is temp+fsync
            // +rename, so a torn snapshot cannot occur. FAIL LOUDLY (as the ledger reader does), never degrade to None —
            // a None here is read as "no snapshot yet" and triggers a from-zero replay that re-stages and REDRIVES every
            // long-pruned effect (mass double-dispatch of her whole history). None means ONLY "absent" (legitimate first boot).
            try
                Some(Json.deserialize<Snapshot>(File.ReadAllText(snapshotPath dir)))
            with ex ->
                failwithf "unreadable snapshot at %s (corruption) — refusing to run rather than replay from zero and redrive pruned effects: %s" (snapshotPath dir) ex.Message
        else
            None

    // ---- outbox (one file per entry; insert preserves an existing entry's status) ----

    let private outboxFile dir id = Path.Combine(outboxDir dir, safe id + ".json")

    // Publish an outbox entry atomically: temp-write + fsync + rename, the same discipline as the snapshot. A crash
    // mid-write leaves only a `.tmp` (skipped by readOutbox's `*.json` glob), never a torn `.json` — so readOutbox
    // always sees a complete entry and recovery never trips on a half-written file.
    let private writeOutboxAtomic (f: string) (e: OutboxEntry) =
        let tmp = f + ".tmp"
        (use fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)
         let bytes = Text.Encoding.UTF8.GetBytes(Json.serialize e)
         fs.Write(bytes, 0, bytes.Length)
         fs.Flush true)
        File.Move(tmp, f, true)

    let putOutboxIfAbsent (dir: string) (e: OutboxEntry) =
        let f = outboxFile dir e.id
        if not (File.Exists f) then writeOutboxAtomic f e

    let updateOutbox (dir: string) (e: OutboxEntry) = writeOutboxAtomic (outboxFile dir e.id) e

    // Mark an entry Done once its result-bearing `Resolved` is journaled — so a crash before this leaves the
    // entry redrivable, never lost. No-op if absent.
    let markDone (dir: string) (id: string) =
        let f = outboxFile dir id
        if File.Exists f then
            let e = Json.deserialize<OutboxEntry>(File.ReadAllText f)
            writeOutboxAtomic f { e with status = Done }

    // All outbox entries in emission order. `Directory.GetFiles` is filesystem-ordered, so we sort by
    // `(seq, index)` to recover `decide`'s effect order (e.g. an `Express` before a same-fold `Wake`).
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

    // ---- armed wakes (her own-time occasions; the sole spontaneous trigger — there is no imposed heartbeat) ----
    //
    // A `Wake` effect arms a durable future `Woke`: one file per armed Instant, keyed by the epoch-ms so arming is
    // idempotent (re-arming the same Instant — e.g. a redriven `Wake` or a non-advancing repeat — is a no-op). The
    // run loop reads these when at rest to fire a due `Woke`, disarming it as it fires; recovery re-reads them, so an
    // armed occasion survives a restart.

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
