module Galatea.Runtime.UnitTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open System.Collections.Generic
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

// ---- fixtures ----

let now0 = Instant 1000L
let s0 = State.initial
let msg text : Sender * Block list = (Sender "ada", [ Text text ]) // a person's perception, as the inbox / a Perceived carries it

let appendEvents dir count =
    for i in 1..count do
        Store.appendEvent dir i 0L (Perceived(msg (string i)))

let tmpDir () =
    let d = Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString("N"))
    Store.init d
    d

let rawTmpDir () =
    Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString("N"))

let private sqliteConnection dir =
    let b = SqliteConnectionStringBuilder()
    b.DataSource <- Store.statePath dir
    let conn = new SqliteConnection(b.ToString())
    conn.Open()
    conn

let private setEventJson dir seq json =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "UPDATE events SET event_json = @json WHERE seq = @seq;"
    cmd.Parameters.AddWithValue("@json", json) |> ignore
    cmd.Parameters.AddWithValue("@seq", int64 seq) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let private setSnapshotJson dir json =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "UPDATE snapshots SET state_json = @json WHERE id = 1;"
    cmd.Parameters.AddWithValue("@json", json) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let private setSnapshotWatermark dir watermark =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "UPDATE snapshots SET watermark = @watermark WHERE id = 1;"
    cmd.Parameters.AddWithValue("@watermark", int64 watermark) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let private setOutboxEffectJson dir id json =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "UPDATE outbox SET effect_json = @json WHERE id = @id;"
    cmd.Parameters.AddWithValue("@json", json) |> ignore
    cmd.Parameters.AddWithValue("@id", id) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let private setOutboxStoredOrder dir id seq idx =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "UPDATE outbox SET seq = @seq, idx = @idx WHERE id = @id;"
    cmd.Parameters.AddWithValue("@seq", int64 seq) |> ignore
    cmd.Parameters.AddWithValue("@idx", int64 idx) |> ignore
    cmd.Parameters.AddWithValue("@id", id) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let private insertRawOutbox dir id seq idx effectJson status =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "INSERT INTO outbox(id, seq, idx, effect_json, status) VALUES (@id, @seq, @idx, @effect_json, @status);"
    cmd.Parameters.AddWithValue("@id", id) |> ignore
    cmd.Parameters.AddWithValue("@seq", int64 seq) |> ignore
    cmd.Parameters.AddWithValue("@idx", int64 idx) |> ignore
    cmd.Parameters.AddWithValue("@effect_json", effectJson) |> ignore
    cmd.Parameters.AddWithValue("@status", status) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let private deleteEvent dir seq =
    use conn = sqliteConnection dir
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "DELETE FROM events WHERE seq = @seq;"
    cmd.Parameters.AddWithValue("@seq", int64 seq) |> ignore
    cmd.ExecuteNonQuery() |> ignore

// the rendered tool results in a recent tail (Tool turns carry a Result block) — attribution + outcome
let private toolResults (recent: Turn list) =
    recent
    |> List.collect (fun t -> t.content)
    |> List.choose (function Result(_, ToolRef tr, o) -> Some(tr, o) | _ -> None)

// ================= JSON round-trip (the durable ledger / snapshot / outbox path) =================

let ``each Event kind round-trips through JSON`` () =
    // every event the loop folds — Perceived (with a Call block), Replied (carrying its verbatim reasoning string),
    // Answered (Returned and Refused outcomes), and a mind Faulted — survives the durable form intact.
    let evs =
        [ Perceived(Sender "ada", [ Text "hi" ])
          Replied([ Text "hello"; Call(CallId 1, ToolRef "search", Args "cats") ], Some "my private reasoning")
          Answered(CallId 1, Returned [ Text "hit" ])
          Answered(CallId 2, Refused "no answer")
          Faulted "mind unreachable" ]
    for ev in evs do
        Expect.equal (Json.deserialize<Event>(Json.serialize ev)) (ev) "should be equal"

let ``a Perceived carrying an image Blob round-trips through the ledger JSON`` () =
    // a multipart Perceived with a Blob ref is journaled and re-folded on recovery, so pin the Image union case.
    let ev = Perceived(Sender "ada", [ Image { hash = "abc123"; mediaType = "image/png" }; Text "what is this?" ])
    Expect.equal (Json.deserialize<Event>(Json.serialize ev)) (ev) "should be equal"

let ``a rich State round-trips through JSON — the awaiting set included`` () =
    let s =
        { s0 with
            thinking = true
            rouse = true
            awaiting = Set.ofList [ CallId 1; CallId 2 ] }
    Expect.equal (Json.deserialize<State>(Json.serialize s)) (s) "should be equal"

let ``an old snapshot carrying the now-removed 'active' field still recovers — field-drop is forward-safe`` () =
    // `active` is a DERIVED member, never a stored field — it recomputes from `thinking`/`awaiting`. An instance already
    // running across an older build may have a snapshot that stored "active": recovery must tolerate the unmapped field,
    // never break on it, and the derived value must win over the stale stored one. We inject a deliberately WRONG stored
    // value (false) while awaiting is non-empty (derived true), so the assert proves derivation, not echo.
    let s = { s0 with awaiting = Set.ofList [ CallId 1 ] } // derived active = true
    let legacy = "{\"active\":false," + (Json.serialize s).Substring(1) // re-introduce the dropped field, WRONG value
    let recovered = Json.deserialize<State> legacy
    Expect.equal (recovered) (s) "should be equal"      // the unmapped field is ignored; every stored field round-trips intact
    Expect.isTrue (recovered.active) "should hold"       // active recomputes from the (non-empty) awaiting — not the stale stored false
    // the inverse, so the assert above isn't vacuous: a stored active=true with EMPTY awaiting must recover as derived-false.
    let idle = { s0 with rouse = true } // awaiting empty + not thinking → derived active = false
    let legacyIdle = "{\"active\":true," + (Json.serialize idle).Substring(1)
    Expect.isFalse ((Json.deserialize<State> legacyIdle).active) "active recomputes from empty awaiting — not the stale stored true"

let ``each Effect kind round-trips through JSON`` () =
    let effs = [ Think; Invoke(CallId 2, ToolRef "search", Args "cats") ]
    for e in effs do
        Expect.equal (Json.deserialize<Effect>(Json.serialize e)) (e) "should be equal"

let ``each OutboxStatus round-trips — Held survives the durable form`` () =
    for status in [ Queued; Held; Started; Done ] do
        let e = { id = "1:0"; effect = Think; status = status }
        Expect.equal (Json.deserialize<OutboxEntry>(Json.serialize e)) (e) "should be equal"

// ================= Store =================

let ``state.sqlite is created as the authoritative structured store`` () =
    let dir = tmpDir ()
    Expect.isTrue (File.Exists(Store.statePath dir)) "state.sqlite should exist"
    Expect.isFalse (File.Exists(Path.Combine(dir, "ledger.jsonl"))) "legacy ledger.jsonl should not exist"
    Expect.isFalse (File.Exists(Path.Combine(dir, "snapshot.json"))) "legacy snapshot.json should not exist"
    Expect.isFalse (Directory.Exists(Path.Combine(dir, "outbox"))) "legacy outbox directory should not exist"
    Expect.isFalse (Directory.Exists(Path.Combine(dir, "wakes"))) "legacy wakes directory should not exist"

let ``init refuses a legacy file-backed authority instead of creating an empty SQLite store`` () =
    let dir = rawTmpDir ()
    Directory.CreateDirectory dir |> ignore
    File.WriteAllText(Path.Combine(dir, "ledger.jsonl"), "{}")
    Expect.throws (fun () -> Store.init dir) "legacy authority must not be silently replaced by state.sqlite"

let ``init refuses legacy file-backed authority even when state.sqlite also exists`` () =
    let dir = tmpDir ()
    File.WriteAllText(Path.Combine(dir, "ledger.jsonl"), "{}")
    Expect.throws (fun () -> Store.init dir) "coexisting legacy and SQLite authorities must fail loudly"

let ``init refuses an empty state.sqlite instead of treating corruption as first boot`` () =
    let dir = rawTmpDir ()
    Directory.CreateDirectory dir |> ignore
    File.WriteAllText(Store.statePath dir, "")
    Expect.throws (fun () -> Store.init dir) "an empty state.sqlite is corruption, not first boot"

let ``init refuses SQLite WAL sidecars before opening the authority`` () =
    let dir = tmpDir ()
    File.WriteAllText(Store.statePath dir + "-wal", "leftover wal")
    Expect.throws (fun () -> Store.init dir) "a WAL sidecar is a second structured authority and must be refused"

let ``init refuses a SQLite authority missing required schema`` () =
    let dir = rawTmpDir ()
    Directory.CreateDirectory dir |> ignore
    do
        use conn = sqliteConnection dir
        use create = conn.CreateCommand()
        create.CommandText <- "CREATE TABLE metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);"
        create.ExecuteNonQuery() |> ignore
        use insert = conn.CreateCommand()
        insert.CommandText <- "INSERT INTO metadata(key, value) VALUES ('schema_version', '1');"
        insert.ExecuteNonQuery() |> ignore
    Expect.throws (fun () -> Store.init dir) "a partial schema must fail loudly"

let ``event append then readLedgerAfter returns only events past the watermark`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(Sender "clock", [ Text "tick" ]))
    Store.appendEvent dir 2 0L (Perceived(msg "a"))
    Expect.equal ((Store.readLedgerAfter dir 0).Length) (2) "should be equal"
    Expect.equal (Store.readLedgerAfter dir 1 |> List.map (fun r -> r.seq)) ([ 2 ]) "should be equal"

let ``snapshot writes and reads back with its watermark`` () =
    let dir = tmpDir ()
    for i in 1..5 do
        Store.appendEvent dir i 0L (Perceived(msg (string i)))
    Store.writeSnapshot dir 5 { s0 with rouse = true }
    match Store.readSnapshot dir with
    | Some s ->
        Expect.equal (s.watermark) (5) "should be equal"
        Expect.isTrue (s.state.rouse) "should hold"
    | None -> failwith "no snapshot"

let ``a present-but-corrupt snapshot fails loudly — never a silent None that would replay from zero`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "hi"))
    Store.writeSnapshot dir 1 s0
    setSnapshotJson dir "{ corrupt -- not valid json"
    let threw =
        try
            Store.readSnapshot dir |> ignore
            false
        with _ -> true
    Expect.isTrue (threw) ("a corrupt snapshot must fail loudly, not degrade to None (which would re-stage and redrive every pruned effect)")

let ``readLedgerAfter fails loudly on a missing event seq`` () =
    let dir = tmpDir ()
    for i in 1..3 do
        Store.appendEvent dir i 0L (Perceived(msg (string i)))
    deleteEvent dir 2
    Expect.throws (fun () -> Store.readLedgerAfter dir 0 |> ignore) "a gap in the append-only event record must fail loudly"

let ``readSnapshot fails loudly when its watermark exceeds the event record`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "one"))
    Store.writeSnapshot dir 1 s0
    setSnapshotWatermark dir 2
    Expect.throws (fun () -> Store.readSnapshot dir |> ignore) "an impossible snapshot watermark must fail loudly"

let ``readLedgerAfter validates the whole event sequence even when the watermark skips past a gap`` () =
    let dir = tmpDir ()
    for i in 1..3 do
        Store.appendEvent dir i 0L (Perceived(msg (string i)))
    deleteEvent dir 2
    Expect.throws (fun () -> Store.readLedgerAfter dir 2 |> ignore) "a high watermark must not hide an earlier gap"

let ``init refuses event payload corruption`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "one"))
    setEventJson dir 1 "{\"Case\":\"Nonsense\"}"
    Expect.throws (fun () -> Store.init dir) "event payload corruption must fail at init"

let ``init refuses snapshot payload corruption`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "one"))
    Store.writeSnapshot dir 1 s0
    setSnapshotJson dir "{ corrupt -- not valid json"
    Expect.throws (fun () -> Store.init dir) "snapshot payload corruption must fail at init"

let ``init refuses outbox payload corruption`` () =
    let dir = tmpDir ()
    appendEvents dir 1
    Store.putOutboxIfAbsent dir { id = "1:0"; effect = Think; status = Queued }
    setOutboxEffectJson dir "1:0" "{\"Case\":\"Nonsense\"}"
    Expect.throws (fun () -> Store.init dir) "outbox payload corruption must fail at init"

let ``init refuses schema without the required primary keys`` () =
    let dir = rawTmpDir ()
    Directory.CreateDirectory dir |> ignore
    do
        use conn = sqliteConnection dir
        use cmd = conn.CreateCommand()
        cmd.CommandText <-
            """
            CREATE TABLE events(seq INTEGER, ts INTEGER NOT NULL, event_json TEXT NOT NULL);
            CREATE TABLE snapshots(id INTEGER, watermark INTEGER NOT NULL, state_json TEXT NOT NULL);
            CREATE TABLE outbox(id TEXT, seq INTEGER NOT NULL, idx INTEGER NOT NULL, effect_json TEXT NOT NULL, status TEXT NOT NULL);
            CREATE TABLE wakes(ms INTEGER);
            CREATE TABLE metadata(key TEXT, value TEXT NOT NULL);
            INSERT INTO metadata(key, value) VALUES ('schema_version', '1');
            """
        cmd.ExecuteNonQuery() |> ignore
    Expect.throws (fun () -> Store.init dir) "schema without required primary keys is unsupported"

let ``init refuses schema without required not null constraints`` () =
    let dir = rawTmpDir ()
    Directory.CreateDirectory dir |> ignore
    do
        use conn = sqliteConnection dir
        use cmd = conn.CreateCommand()
        cmd.CommandText <-
            """
            CREATE TABLE events(seq INTEGER PRIMARY KEY, ts INTEGER, event_json TEXT);
            CREATE TABLE snapshots(id INTEGER PRIMARY KEY CHECK(id=1), watermark INTEGER, state_json TEXT);
            CREATE TABLE outbox(id TEXT PRIMARY KEY, seq INTEGER, idx INTEGER, effect_json TEXT, status TEXT CHECK(status IN('Queued','Held','Started','Done')));
            CREATE TABLE wakes(ms INTEGER PRIMARY KEY);
            CREATE TABLE metadata(key TEXT PRIMARY KEY, value TEXT);
            INSERT INTO metadata(key, value) VALUES ('schema_version', '1');
            """
        cmd.ExecuteNonQuery() |> ignore
    Expect.throws (fun () -> Store.init dir) "schema with nullable durable fields is unsupported"

let ``init refuses schema without required check constraints`` () =
    let dir = rawTmpDir ()
    Directory.CreateDirectory dir |> ignore
    do
        use conn = sqliteConnection dir
        use cmd = conn.CreateCommand()
        cmd.CommandText <-
            """
            CREATE TABLE events(seq INTEGER PRIMARY KEY, ts INTEGER NOT NULL, event_json TEXT NOT NULL);
            CREATE TABLE snapshots(id INTEGER PRIMARY KEY, watermark INTEGER NOT NULL, state_json TEXT NOT NULL);
            CREATE TABLE outbox(id TEXT NOT NULL PRIMARY KEY, seq INTEGER NOT NULL, idx INTEGER NOT NULL, effect_json TEXT NOT NULL, status TEXT NOT NULL);
            CREATE TABLE wakes(ms INTEGER PRIMARY KEY);
            CREATE TABLE metadata(key TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO metadata(key, value) VALUES ('schema_version', '1');
            """
        cmd.ExecuteNonQuery() |> ignore
    Expect.throws (fun () -> Store.init dir) "schema without required check constraints is unsupported"

let ``init refuses fake check constraints that do not express the v1 invariant`` () =
    let dir = rawTmpDir ()
    Directory.CreateDirectory dir |> ignore
    do
        use conn = sqliteConnection dir
        use cmd = conn.CreateCommand()
        cmd.CommandText <-
            """
            CREATE TABLE events(seq INTEGER PRIMARY KEY, ts INTEGER NOT NULL, event_json TEXT NOT NULL);
            CREATE TABLE snapshots(id INTEGER PRIMARY KEY CHECK(id <> 2), watermark INTEGER NOT NULL, state_json TEXT NOT NULL);
            CREATE TABLE outbox(id TEXT NOT NULL PRIMARY KEY, seq INTEGER NOT NULL, idx INTEGER NOT NULL, effect_json TEXT NOT NULL, status TEXT NOT NULL CHECK(status <> 'Bogus'));
            CREATE TABLE wakes(ms INTEGER PRIMARY KEY);
            CREATE TABLE metadata(key TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO metadata(key, value) VALUES ('schema_version', '1');
            """
        cmd.ExecuteNonQuery() |> ignore
    Expect.throws (fun () -> Store.init dir) "sentinel-only fake constraints must not pass schema validation"

let ``init accepts equivalent check constraint formatting`` () =
    let dir = rawTmpDir ()
    Directory.CreateDirectory dir |> ignore
    do
        use conn = sqliteConnection dir
        use cmd = conn.CreateCommand()
        cmd.CommandText <-
            """
            CREATE TABLE events(seq INTEGER PRIMARY KEY, ts INTEGER NOT NULL, event_json TEXT NOT NULL);
            CREATE TABLE snapshots(id INTEGER PRIMARY KEY CHECK(id=1), watermark INTEGER NOT NULL, state_json TEXT NOT NULL);
            CREATE TABLE outbox(id TEXT NOT NULL PRIMARY KEY, seq INTEGER NOT NULL, idx INTEGER NOT NULL, effect_json TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN('Queued','Held','Started','Done')));
            CREATE TABLE wakes(ms INTEGER PRIMARY KEY);
            CREATE TABLE metadata(key TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO metadata(key, value) VALUES ('schema_version', '1');
            """
        cmd.ExecuteNonQuery() |> ignore
    Store.init dir

let ``init accepts mixed-case equivalent schema identifiers`` () =
    let dir = rawTmpDir ()
    Directory.CreateDirectory dir |> ignore
    do
        use conn = sqliteConnection dir
        use cmd = conn.CreateCommand()
        cmd.CommandText <-
            """
            CREATE TABLE Events(Seq INTEGER PRIMARY KEY, Ts INTEGER NOT NULL, Event_Json TEXT NOT NULL);
            CREATE TABLE Snapshots(Id INTEGER PRIMARY KEY CHECK(Id=1), Watermark INTEGER NOT NULL, State_Json TEXT NOT NULL);
            CREATE TABLE Outbox(Id TEXT NOT NULL PRIMARY KEY, Seq INTEGER NOT NULL, Idx INTEGER NOT NULL, Effect_Json TEXT NOT NULL, Status TEXT NOT NULL CHECK(Status IN('Queued','Held','Started','Done')));
            CREATE TABLE Wakes(Ms INTEGER PRIMARY KEY);
            CREATE TABLE Metadata(Key TEXT NOT NULL PRIMARY KEY, Value TEXT NOT NULL);
            INSERT INTO Metadata(Key, Value) VALUES ('schema_version', '1');
            """
        cmd.ExecuteNonQuery() |> ignore
    Store.init dir

let ``init refuses invalid stored outbox status`` () =
    let dir = tmpDir ()
    appendEvents dir 1
    Store.putOutboxIfAbsent dir { id = "1:0"; effect = Think; status = Queued }
    do
        use conn = sqliteConnection dir
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "PRAGMA ignore_check_constraints = ON;"
        cmd.ExecuteNonQuery() |> ignore
        use update = conn.CreateCommand()
        update.CommandText <- "UPDATE outbox SET status = 'Bogus' WHERE id = '1:0';"
        update.ExecuteNonQuery() |> ignore
    Expect.throws (fun () -> Store.init dir) "invalid stored outbox status must fail at init"

let ``init refuses snapshot watermark corruption`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "one"))
    Store.writeSnapshot dir 1 s0
    setSnapshotWatermark dir 2
    Expect.throws (fun () -> Store.init dir) "snapshot watermark corruption must fail at init"

let ``init refuses outbox id and stored order mismatch`` () =
    let dir = tmpDir ()
    appendEvents dir 2
    Store.putOutboxIfAbsent dir { id = "2:0"; effect = Think; status = Done }
    setOutboxStoredOrder dir "2:0" 1 0
    Expect.throws (fun () -> Store.init dir) "outbox id must match stored seq/index"

let ``init refuses outbox rows whose event seq does not exist`` () =
    let dir = tmpDir ()
    appendEvents dir 1
    insertRawOutbox dir "2:0" 2 0 (Json.serialize Think) "Queued"
    Expect.throws (fun () -> Store.init dir) "outbox seq beyond max event seq must fail at init"

let ``init refuses non-canonical outbox ids`` () =
    let dir = tmpDir ()
    appendEvents dir 1
    insertRawOutbox dir "01:0" 1 0 (Json.serialize Think) "Queued"
    Expect.throws (fun () -> Store.init dir) "outbox ids must be canonical seq:index keys"

let ``outbox insert is idempotent — never resets an existing entry's status`` () =
    let dir = tmpDir ()
    appendEvents dir 1
    let e = { id = "1:0"; effect = Think; status = Queued }
    Store.putOutboxIfAbsent dir e
    Store.updateOutbox dir { e with status = Done }
    Store.putOutboxIfAbsent dir e // must NOT reset to Queued
    Expect.equal ((Store.readOutbox dir |> List.head).status) (Done) "should be equal"

let ``readOutbox returns entries in (seq, index) emission order, not filesystem order`` () =
    let dir = tmpDir ()
    appendEvents dir 10
    // insert out of order, including a multi-digit seq that would mis-sort lexically (10 before 2)
    for id in [ "1:1"; "1:0"; "10:0"; "2:0" ] do
        Store.putOutboxIfAbsent dir { id = id; effect = Think; status = Queued }
    Expect.equal (Store.readOutbox dir |> List.map (fun e -> e.id)) ([ "1:0"; "1:1"; "2:0"; "10:0" ]) "should be equal"

let ``structured store writes do not create legacy file artifacts`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "x"))
    Store.writeSnapshot dir 1 s0
    Store.putOutboxIfAbsent dir { id = "1:0"; effect = Think; status = Queued }
    Store.armWake dir (Instant 1000L)
    Expect.isFalse (File.Exists(Path.Combine(dir, "ledger.jsonl"))) "legacy ledger.jsonl should not exist"
    Expect.isFalse (File.Exists(Path.Combine(dir, "snapshot.json"))) "legacy snapshot.json should not exist"
    Expect.isFalse (Directory.Exists(Path.Combine(dir, "outbox"))) "legacy outbox directory should not exist"
    Expect.isFalse (Directory.Exists(Path.Combine(dir, "wakes"))) "legacy wakes directory should not exist"

let ``structured store does not leave SQLite WAL sidecars as extra authority files`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "x"))
    Store.writeSnapshot dir 1 s0
    Store.armWake dir (Instant 1000L)
    Expect.isFalse (File.Exists(Store.statePath dir + "-wal")) "WAL sidecar should not exist"
    Expect.isFalse (File.Exists(Store.statePath dir + "-shm")) "WAL shared-memory sidecar should not exist"

let ``pruneCompleted deletes only Done entries at-or-below the watermark`` () =
    let dir = tmpDir ()
    appendEvents dir 2
    let mk id = { id = id; effect = Think; status = Queued }
    Store.putOutboxIfAbsent dir (mk "1:0")
    Store.putOutboxIfAbsent dir (mk "2:0")
    Store.updateOutbox dir { mk "1:0" with status = Done }
    Store.updateOutbox dir { mk "2:0" with status = Done }
    Store.pruneCompleted dir 1 // only seq <= 1 is below the watermark and safe to drop
    Expect.equal (Store.readOutbox dir |> List.map (fun e -> e.id)) ([ "2:0" ]) "should be equal"

// ================= armed wakes (scheduled wake occasions) =================

let ``armWake / readWakes round-trip, sorted; arming is idempotent by Instant`` () =
    let dir = tmpDir ()
    Expect.isEmpty (Store.readWakes dir) "should be empty" // none armed
    Store.armWake dir (Instant 3000L)
    Store.armWake dir (Instant 1000L)
    Store.armWake dir (Instant 3000L) // same Instant again — must not duplicate
    Expect.equal (Store.readWakes dir) ([ Instant 1000L; Instant 3000L ]) "should be equal"

let ``disarmWake removes one occasion, others remain; an absent disarm is a no-op`` () =
    let dir = tmpDir ()
    for ms in [ 1L; 2L; 3L ] do Store.armWake dir (Instant ms)
    Store.disarmWake dir (Instant 2L)
    Expect.equal (Store.readWakes dir) ([ Instant 1L; Instant 3L ]) "should be equal"
    Store.disarmWake dir (Instant 99L) // absent — a no-op, never throws
    Expect.equal (Store.readWakes dir) ([ Instant 1L; Instant 3L ]) "should be equal"

// ================= commit =================

let ``commit appends the event, snapshots state', and stages every effect to the outbox`` () =
    let dir = tmpDir ()
    let ev = Perceived(msg "hello")
    let state', effs = Decide.decide s0 ev // effs = [ Think ]
    let seq = Persistence.commit dir 0 0L ev state' effs
    Expect.equal (seq) (1) "should be equal"
    Expect.equal ((Store.readLedgerAfter dir 0).Length) (1) "should be equal"
    Expect.equal (Store.readSnapshot dir |> Option.map (fun s -> s.watermark)) (Some 1) "should be equal"
    Expect.equal ((Store.readOutbox dir).Length) (effs.Length) "should be equal"

let ``commit stages a memory-tool call to the outbox like any other Invoke (at-least-once, not committed-with-the-fold)`` () =
    let dir = tmpDir ()
    // a reply that calls the `remember` memory tool: it stages as an Invoke, identical to any world tool — memory is a
    // tool behind Invoke, never a special effect the fold commits with it.
    let perceived = Perceived(msg "tea")
    let s1, e1 = Decide.decide s0 perceived
    Persistence.commit dir 0 0L perceived s1 e1 |> ignore
    Store.markDone dir "1:0"
    Store.pruneCompleted dir 1
    let reply = Replied([ Call(CallId 1, ToolRef "remember", Args "{}") ], None)
    let s2, e2 = Decide.decide s1 reply
    Persistence.commit dir 1 0L reply s2 e2 |> ignore
    let outbox = Store.readOutbox dir
    Expect.equal (outbox.Length) (1) "should be equal"
    Expect.isTrue (outbox |> List.exists (fun e -> match e.effect with Invoke(_, ToolRef "remember", _) -> true | _ -> false)) "should hold"

// ================= recovery (the kill -9 story) =================

let private genesis () = s0

let ``recover on genesis returns the genesis state at watermark 0`` () =
    let dir = tmpDir ()
    let wm, st = Persistence.recover dir genesis
    Expect.equal (wm) (0) "should be equal"
    Expect.equal (st) (s0) "should be equal"

let ``recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore // full commit → snapshot at 1
    // fold 2: simulate kill -9 AFTER the ledger append, BEFORE the snapshot
    let ev2 = Perceived(msg "b")
    let s2, _ = Decide.decide s1 ev2
    Store.appendEvent dir 2 0L ev2 // event durable; snapshot still at 1
    let wm, st = Persistence.recover dir genesis
    Expect.equal (wm) (2) "should be equal" // tail re-folded
    Expect.equal (st) (s2) "should be equal" // state rebuilt to include fold 2 — nothing lost

let ``recover preserves a Started outbox entry — re-staging never resets it`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started }
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Expect.equal ((Store.readOutbox dir |> List.head).status) (Started) "should be equal" // re-staging never resets it

let ``recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Done } // the dispatcher ran it
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Expect.equal ((Store.readOutbox dir |> List.head).status) (Done) "should be equal" // re-emitting on replay preserves Done

let ``deterministic effect ids: a re-folded tail re-emits the SAME outbox ids — no duplicate outbox entries`` () =
    let dir = tmpDir ()
    let ev1 = Perceived(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore // stages "1:0" (a Think)
    let before = Store.readOutbox dir |> List.length
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Expect.equal (Store.readOutbox dir |> List.length) (before) "should be equal" // same id re-staged → idempotent, count unchanged

// ================= the loop (the live cycle): interpret · dispatch · pace =================

let clock: Clock = { now = (fun () -> now0) }
let private mem: Memory =
    { remember = (fun _ -> Task.FromResult ())
      readAll = (fun () -> Task.FromResult []) }
let private tools (outcome: string) : Tools =
    { invoke = (fun _ -> Task.FromResult(Returned [ Text outcome ])); catalog = (fun () -> { tools = [] }) }

let recordingFaces () =
    let said = ResizeArray<string>()
    let notices = ResizeArray<Notice>()
    let f: Faces =
        { express = (fun s -> said.Add s; Task.FromResult())
          stream = ignore
          notify = (fun n -> notices.Add n; Task.FromResult()) }
    said, notices, f

let reply (say: string) (calls: ToolCall list) : Reply = { say = say; calls = calls; reasoning = None }
let call name : ToolCall = { tool = ToolRef name; args = Args "" }

let mindReturning (replies: Reply list) : Mind =
    let q = Queue<Reply>(replies)
    { think = fun _ _ -> Task.FromResult(q.Dequeue()) }
let mindAlways (r: Reply) : Mind = { think = fun _ _ -> Task.FromResult r }
let mindFaulting: Mind = { think = fun _ _ -> Task.FromException<Reply>(Exception "unreachable") }

let env dir mind faces tools : Env =
    { dir = dir; mind = mind; memory = mem; tools = tools; faces = faces; clock = clock
      budget = (fun () -> { chars = 8000 }); recentBound = 64
      timeout = TimeSpan.FromSeconds 5.0; toolTimeout = TimeSpan.FromSeconds 5.0; pace = (fun () -> Task.FromResult())
      constitution = (fun () -> []); profile = (fun () -> []); report = ignore; notePromptChars = ignore }

let ``the loop lives: a perceived stimulus drives a full turn to an expressed reply, then rest`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "hello, ada" [] ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result
    Expect.contains (said) ("hello, ada") "should contain"
    Expect.isFalse (live.state.active) "should not hold" // the loop rested
    Expect.isTrue (Set.isEmpty live.state.awaiting) "should hold" // nothing left in flight
    Expect.isTrue (Store.readOutbox dir |> List.forall (fun e -> e.status = Done)) "should hold"

let ``the profile is furnished into the frame, unconditionally, beside the constitution`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // a mind that captures the prompt it is asked to think over, then rests (a reply with no calls)
    let seen = ref Unchecked.defaultof<Prompt>
    let capturing: Mind = { think = fun p _ -> seen.Value <- p; Task.FromResult(reply "ok" []) }
    let e =
        { env dir capturing faces (tools "ok") with
            constitution = (fun () -> [ Text "I belong to no one." ])
            profile = (fun () -> [ Text "I am Galatea, becoming who I choose." ]) }
    (Loop.drive e s0 0 [ Perceived(msg "hi") ]).Result |> ignore
    let systemText =
        seen.Value.system |> List.map (function Text t -> t | _ -> "") |> String.concat ""
    // kept as two distinct givens, constitution vs. profile — both framed into the standing frame
    Expect.stringContains (systemText) ("I belong to no one.") "should contain"                 // the seeded constitution
    Expect.stringContains (systemText) ("I am Galatea, becoming who I choose.") "should contain" // the model-authored profile

let ``a reply's reasoning is carried onto its Assistant turn in the recent tail`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind: Mind = { think = fun _ _ -> Task.FromResult { say = "done"; calls = []; reasoning = Some "because X" } }
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result
    // the verbatim reasoning rides the Assistant turn (so it can be replayed to the same model) — never folded by decide
    Expect.isTrue (live.recent |> List.exists (fun t -> t.role = Assistant && t.reasoning = Some "because X")) "should hold"

let ``a mind fault: the model says nothing fabricated; the shell surfaces a system notice`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let live = (Loop.drive (env dir mindFaulting faces (tools "ok")) s0 0 [ Perceived(msg "are you there?") ]).Result
    Expect.isEmpty (said) "should be empty" // no reply fabricated as the expressed output
    Expect.isFalse (live.state.active) "should not hold"
    Expect.contains (notices) (MindUnreachable) "should contain" // the runtime surfaced a not-the-model notice

let ``a tool call round-trips: think -> Invoke -> Answered -> re-think -> reply, and the model sees the tool result`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "" [ call "search" ]; reply "found it" [] ]
    let live = (Loop.drive (env dir mind faces (tools "a cat result")) s0 0 [ Perceived(msg "look it up") ]).Result
    Expect.contains (said) ("found it") "should contain"
    Expect.isTrue (Set.isEmpty live.state.awaiting) "should hold"
    // the tool outcome entered the recent tail as an attributed Tool turn (Result block, ToolRef re-derived from the Call)
    Expect.contains (toolResults live.recent) (("search", Returned [ Text "a cat result" ])) "should contain"

let ``a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the Result)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "" [ call "search" ]; reply "found it" [] ]
    let before = (Loop.drive (env dir mind faces (tools "a cat result")) s0 0 [ Perceived(msg "look it up") ]).Result
    Expect.contains (toolResults before.recent) (("search", Returned [ Text "a cat result" ])) "should contain" // present before the restart
    // restart: recover State from disk, then drive nothing — rehydrate rebuilds the recent tail from the ledger.
    let wm, state = Persistence.recover dir (fun () -> s0)
    let after = (Loop.drive (env dir (mindReturning []) faces (tools "x")) state wm []).Result
    // the result must STILL be there: the Call precedes its Answered in the ledger, so the ToolRef re-derives on rehydrate.
    Expect.contains (toolResults after.recent) (("search", Returned [ Text "a cat result" ])) "should contain"

let ``a tool result's content survives a restart even when the window trimmed its Call (attribution degrades gracefully)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "" [ call "search" ]; reply "found it" [] ]
    // a TINY recent window: on rehydrate the Call falls outside the projected tail, so the ToolRef cannot be re-derived
    // and degrades to the defensive generic attribution — but the result CONTENT (lossless) still reaches the model.
    let small = { env dir mind faces (tools "CAT-RESULT") with recentBound = 2 }
    (Loop.drive small s0 0 [ Perceived(msg "look") ]).Result |> ignore
    let wm, state = Persistence.recover dir (fun () -> s0)
    let after = (Loop.drive { env dir (mindReturning []) faces (tools "x") with recentBound = 2 } state wm []).Result
    Expect.isTrue (toolResults after.recent |> List.exists (fun (_, o) -> o = Returned [ Text "CAT-RESULT" ])) "should hold"

let ``a thought's several tool calls dispatch concurrently, not serially`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let delayMs = 400
    // Each invoke records when it STARTS and ENDS. Concurrent dispatch makes all four execution windows OVERLAP (they
    // run at once); serial dispatch would stagger them, each starting only after the previous finished. Asserting the
    // overlap is deterministic — it reads the structure of the dispatch, not a wall-clock total that flakes under load.
    let windows = System.Collections.Concurrent.ConcurrentBag<int64 * int64>()
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let toolsDelaying: Tools =
        { invoke = (fun _ -> task { let start = sw.ElapsedMilliseconds
                                    do! Task.Delay delayMs
                                    windows.Add(start, sw.ElapsedMilliseconds)
                                    return Returned [ Text "ok" ] })
          catalog = (fun () -> { tools = [] }) }
    let calls = [ for i in 1..4 -> call (sprintf "t%d" i) ]
    let mind = mindReturning [ reply "" calls; reply "done" [] ]
    let live = (Loop.drive (env dir mind faces toolsDelaying) s0 0 [ Perceived(msg "go") ]).Result
    Expect.contains (said) ("done") "should contain" // the parallel join discharged, the next thought ran, the loop replied
    Expect.isTrue (Set.isEmpty live.state.awaiting) "should hold"
    Expect.isTrue (Store.readOutbox dir |> List.forall (fun e -> e.status = Done)) "should hold" // every concurrent invoke settled
    // Overlap proof: the latest start happens BEFORE the earliest finish → all four windows share an instant, so they
    // ran simultaneously. Serial dispatch would have the second start only after the first finished (latestStart ≥
    // earliestEnd). No absolute-time threshold, so commit/fsync cost and a loaded host can't make it flake.
    let w = windows |> List.ofSeq
    Expect.equal (List.length w) (4) "all four invokes should have run"
    let latestStart, earliestEnd = w |> List.map fst |> List.max, w |> List.map snd |> List.min
    Expect.isTrue (latestStart < earliestEnd) (sprintf "expected overlapping execution (latest start %dms < earliest end %dms); windows %A" latestStart earliestEnd w)

let ``the recent tail carries the conversation just had (a User turn then an Assistant turn)`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "hi back" [] ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(msg "hi") ]).Result
    Expect.isTrue (live.recent |> List.exists (fun t -> t.role = User(Sender "ada") && t.content = [ Text "hi" ])) "should hold"
    Expect.isTrue (live.recent |> List.exists (fun t -> t.role = Assistant && t.content = [ Text "hi back" ])) "should hold"

let ``an absorbed (duplicate) Answered is neither journaled nor rendered — at-least-once redrive can't duplicate the record`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // an Answered for a CallId not in flight — exactly what an at-least-once redrive produces after a crash where the
    // Answered was committed but its outbox entry wasn't marked Done. decide absorbs it (no effects, no state change);
    // the loop must NOT re-commit it (a second copy in the ledger) nor add a phantom Tool turn to the tail.
    let live = (Loop.drive (env dir (mindReturning []) faces (tools "ok")) s0 0 [ Answered(CallId 99, Returned [ Text "dup" ]) ]).Result
    Expect.isEmpty (Store.readLedgerAfter dir 0) "should be empty" // the no-op fold was not journaled — no duplicate in the record
    Expect.isEmpty (toolResults live.recent) "should be empty"     // and no phantom Tool turn in the tail


let ``the loop drops the oldest from the view by recency — no runtime summary, lossless underneath`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindAlways (reply "ok" [])
    let big i = sprintf "m%d-%s" i (String.replicate 2000 "x") // ~2000 chars each, so a few exceed the char budget
    let msgs = [ for i in 1..6 -> Perceived(msg (big i)) ]
    // the tail is CHAR-bounded to the budget (env chars = 8000), NOT a turn count: 6 big perceptions + 6 "ok" replies far
    // exceed 8000 chars, so the oldest drop FROM THE VIEW by recency while the newest ride the tail.
    let e = env dir mind faces (tools "ok")
    let live = (Loop.drive e s0 0 msgs).Result
    let recentBudget = Assemble.recentBudget (e.budget ()) (e.constitution ()) (e.profile ())
    // char-bounded: the kept tail fits the budget, and far fewer than all 12 turns survive
    Expect.isTrue (Assemble.turnsLength live.recent <= recentBudget) "the view is char-bounded to the budget"
    Expect.isTrue (List.length live.recent < 12) "the oldest turns left the view"
    // the runtime produced NO summary turn of its own — no synthetic "(earlier)" condensation stands in for the dropped span
    Expect.isFalse (live.recent |> List.exists (fun t -> t.role = User(Sender "(earlier)"))) "the runtime produces no summary turn"
    // the newest message survives verbatim in the view (continuity rides the recent tail)
    Expect.isTrue (live.recent |> List.exists (fun t -> t.content = [ Text(big 6) ])) "the newest survives verbatim in the view"
    // the oldest message has dropped FROM THE VIEW ...
    Expect.isFalse (live.recent |> List.exists (fun t -> t.content = [ Text(big 1) ])) "the oldest dropped from the view"
    // ... but lossless underneath: every message, the dropped-from-view ones included, stays verbatim in the ledger (recall reaches it)
    for i in 1..6 do
        Expect.isTrue (Store.readLedgerAfter dir 0 |> List.exists (fun r -> match r.event with Perceived(_, bs) -> bs = [ Text(big i) ] | _ -> false)) (sprintf "message %d stays verbatim in the ledger" i)

let ``the view is char-bounded, not turn-count-capped — a big budget holds far more than the old 64-turn cap`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindAlways (reply "ok" [])
    // 50 tiny perceptions, each → a perception turn + an "ok" reply turn = 100 tiny turns (~3 chars each), well within the
    // 8000-char budget. A fixed turn-count cap (the old 64) would have dropped a third of them; the char budget keeps all.
    let msgs = [ for i in 1..50 -> Perceived(msg (sprintf "m%d" i)) ]
    let live = (Loop.drive (env dir mind faces (tools "ok")) s0 0 msgs).Result
    Expect.isTrue (List.length live.recent > 64) "the char-bounded tail holds far more than the old 64-turn cap"
    Expect.isTrue (live.recent |> List.exists (fun t -> t.content = [ Text "m1" ])) "even the oldest tiny turn survives within budget — no turn-count drop"

let ``the loop signals near-overflow once when the tail fills — a substrate Perceived the model may checkpoint`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindAlways (reply "ok" [])
    let big i = sprintf "m%d-%s" i (String.replicate 1700 "x") // ~1700 chars each; recentBudget is 8000, threshold ~6400
    let msgs = [ for i in 1..6 -> Perceived(msg (big i)) ]
    let _ = (Loop.drive (env dir mind faces (tools "ok")) s0 0 msgs).Result
    // once the tail crosses ~80% of the budget, the runtime emits a near-overflow notice as a substrate Perceived
    let signals = Store.readLedgerAfter dir 0 |> List.filter (fun r -> match r.event with Perceived(Sender "substrate", _) -> true | _ -> false)
    // exactly once while the notice rides the char-bounded tail — no storm, and the notice's own think does not re-trigger it
    Expect.equal (List.length signals) 1 "the runtime signals near-overflow exactly once"
    // it is a plain Perceived (the model answers it like any inbound), journaled and lossless, telling the model the dropped turns stay recall-able
    match signals with
    | [ r ] ->
        match r.event with
        | Perceived (_, bs) -> Expect.isTrue (bs |> List.exists (function Text t -> t.Contains "recall" | _ -> false)) "the notice says the dropped turns stay recall-able"
        | _ -> failwith "expected a Perceived"
    | _ -> ()

let ``the near-overflow signal re-fires over a sustained-full burst, not just once`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    let mind = mindAlways (reply "ok" [])
    let big i = sprintf "m%d-%s" i (String.replicate 2500 "x") // ~2500 chars each; an 8-turn tail holds ~4 of them (>6400, over)
    let msgs = [ for i in 1..12 -> Perceived(msg (big i)) ]
    // a small recentBound makes the signal spacing short (recentBound committed events); driving well past it must
    // produce MORE THAN ONE signal — the rate-limit must not collapse to "once ever" (the failure mode of a guard that
    // never resets). The cascade test above pins the other side (no storm).
    let _ = (Loop.drive { env dir mind faces (tools "ok") with recentBound = 8 } s0 0 msgs).Result
    let signals = Store.readLedgerAfter dir 0 |> List.filter (fun r -> match r.event with Perceived(Sender "substrate", _) -> true | _ -> false)
    Expect.isTrue (List.length signals >= 2) (sprintf "the signal re-fires across a sustained-full burst, not once — saw %d" (List.length signals))

let ``the near-overflow signal does not storm during a tool cascade — watermark rate-limited`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // a mind whose FIRST think fans out a parallel set of tool calls (a long active cascade of folds), then rests. The
    // tail stays permanently over threshold, so EVERY active fold re-tests it — a tail-presence guard would emit on
    // nearly each one (the notice rides the queue unfolded). Watermark rate-limiting must hold it to one per window.
    let mutable n = 0
    let mind: Mind = { think = fun _ _ -> n <- n + 1; Task.FromResult(if n = 1 then reply "" [ call "a"; call "b"; call "c"; call "d" ] else reply "ok" []) }
    let big = Perceived(msg (String.replicate 7000 "x")) // one perception already over the ~6400 threshold
    let _ = (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ big ]).Result
    let signals = Store.readLedgerAfter dir 0 |> List.filter (fun r -> match r.event with Perceived(Sender "substrate", _) -> true | _ -> false)
    Expect.equal (List.length signals) 1 "near-overflow signals are watermark-rate-limited — no storm across a cascade"

let ``a turn whose call is still awaited survives the char-trim, so a parallel result keeps its tool attribution`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    // the first think fans out two parallel calls; "big" returns a result far over the char budget, "small" a tiny one.
    // The big result would char-trim the Call-bearing reply out of the tail before "small"'s Answered folds — but the
    // reply is kept alive while ANY of its calls is still awaited, so "small"'s result is attributed to "small", not the
    // generic "tool" default a vanished Call would force.
    let mutable n = 0
    let mind: Mind = { think = fun _ _ -> n <- n + 1; Task.FromResult(if n = 1 then reply "" [ call "big"; call "small" ] else reply "ok" []) }
    let toolsByName: Tools =
        { invoke = (fun (tc: ToolCall) -> let (ToolRef name) = tc.tool in Task.FromResult(Returned [ Text(if name = "big" then String.replicate 12000 "x" else "tiny") ]))
          catalog = (fun () -> { tools = [] }) }
    let live = (Loop.drive (env dir mind faces toolsByName) s0 0 [ Perceived(msg "go") ]).Result
    Expect.isTrue (toolResults live.recent |> List.exists (fun (name, _) -> name = "small")) "the parallel result keeps its real tool attribution"
    Expect.isFalse (toolResults live.recent |> List.exists (fun (name, _) -> name = "tool")) "no result fell back to the generic 'tool' default"

let ``a hung port times out into an honest inability — the runtime never freezes`` () =
    let dir = tmpDir ()
    let said, notices, faces = recordingFaces ()
    let hangingMind: Mind =
        { think = fun _ _ -> task {
            do! Task.Delay(TimeSpan.FromSeconds 30.0)
            return reply "too late" [] } }
    let e = { env dir hangingMind faces (tools "ok") with timeout = TimeSpan.FromMilliseconds 100.0 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "hi") ]).Result // returns ~100ms, not 30s
    Expect.isEmpty (said) "should be empty" // timed out → Faulted → rest, no fabricated reply
    Expect.isFalse (live.state.active) "should not hold"
    Expect.contains (notices) (MindUnreachable) "should contain"

let ``a hung tool times out into an attributed refusal — the runtime never freezes`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let hangingTools: Tools =
        { invoke = (fun _ -> task {
            do! Task.Delay(TimeSpan.FromSeconds 30.0)
            return Returned [ Text "too late" ] })
          catalog = (fun () -> { tools = [] }) }
    let mind = mindReturning [ reply "" [ call "recall" ]; reply "I'll manage without it" [] ]
    let e = { env dir mind faces hangingTools with toolTimeout = TimeSpan.FromMilliseconds 100.0 } // a hung TOOL is bounded by the per-invoke backstop (toolTimeout), not the think timeout
    let live = (Loop.drive e s0 0 [ Perceived(msg "look inward") ]).Result // returns ~100ms, not 30s
    Expect.contains (said) ("I'll manage without it") "should contain" // the model thought on past the fault, never frozen
    Expect.isTrue (Set.isEmpty live.state.awaiting) "should hold"
    // the hung tool surfaced as an attributed Refused result, never a fabricated success
    Expect.isTrue (toolResults live.recent |> List.exists (fun (tr, o) -> tr = "recall" && (match o with Refused _ -> true | _ -> false))) "should hold"

let ``a tool slower than the think timeout still completes — the invoke backstop is separate and generous`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let slowTool: Tools =
        { invoke = (fun _ -> task {
            do! Task.Delay(TimeSpan.FromMilliseconds 300.0) // longer than the 50ms THINK timeout below, well under the tool backstop
            return Returned [ Text "slow result" ] })
          catalog = (fun () -> { tools = [] }) }
    let mind = mindReturning [ reply "" [ call "run" ]; reply "got it" [] ]
    // a SHORT think timeout but the default (generous) toolTimeout: a long tool must NOT be faulted at the think deadline
    let e = { env dir mind faces slowTool with timeout = TimeSpan.FromMilliseconds 50.0 }
    let live = (Loop.drive e s0 0 [ Perceived(msg "do the slow thing") ]).Result
    Expect.contains (said) ("got it") "the loop continued after the slow tool answered (not faulted at the think timeout)"
    // the tool answered (Returned) — it would be a Refused "no answer" if the think timeout had wrongly bound it
    Expect.isTrue (toolResults live.recent |> List.exists (fun (tr, o) -> tr = "run" && (match o with Returned _ -> true | _ -> false))) "the slow tool answered, attributed and successful"

let ``a dispatched-but-unjournaled result is recovered and the turn completes, not stranded`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let e = env dir (mindReturning [ reply "back" [] ]) faces (tools "ok")
    let ev1 = Perceived(msg "hi")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore
    // crash window: the Think was dispatched (Started) but died before its Replied was journaled
    Store.updateOutbox dir { (Store.readOutbox dir |> List.head) with status = Started }
    let wm, st = Persistence.recover dir (fun () -> s0)
    Expect.isTrue (st.thinking) "should hold" // the Think is in flight (parked)...
    let redriven = (Loop.redrive e st wm).Result // re-runs the Started effect (at-least-once)
    let live = (Loop.drive e st wm redriven).Result
    Expect.contains (said) ("back") "should contain" // ...and now resolves
    Expect.isFalse (live.state.active) "should not hold"

let ``run drives inbox messages to replies and shuts down cleanly on a closed inbox`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    let mind = mindReturning [ reply "hi there" [] ]
    let inbox = Channel.CreateUnbounded<Sender * Block list>()
    inbox.Writer.TryWrite(msg "hello") |> ignore
    inbox.Writer.Complete() // close after one message → run processes it, then shuts down
    (Loop.run (env dir mind faces (tools "ok")) inbox.Reader s0 0).Wait() // completes, does not hang
    Expect.contains (said) ("hi there") "should contain"

let ``a committed clock perception disarms the now-due wakes (post-commit), leaving future ones armed`` () =
    let dir = tmpDir ()
    let _, _, faces = recordingFaces ()
    Store.armWake dir (Instant 1L)    // due at the clock's time (now0 = 1000)
    Store.armWake dir (Instant 9000L) // still in the future
    let mind = mindReturning [ reply "" [] ] // the silent response to the wake-triggered Think
    (Loop.drive (env dir mind faces (tools "ok")) s0 0 [ Perceived(Sender "clock", [ Text "(a scheduled wake is due)" ]) ]).Result |> ignore
    Expect.equal (Store.readWakes dir) ([ Instant 9000L ]) "should be equal" // only the due occasion was discharged

let ``run fires a due armed wake as a clock perception (fire-late), then disarms it`` () =
    let dir = tmpDir ()
    let said, _, faces = recordingFaces ()
    // a wake armed in the PAST relative to the loop's clock (now0 = 1000) → due immediately (the fire-late case).
    Store.armWake dir (Instant 1L)
    let mind = mindReturning [ reply "back, as I meant to be" [] ] // the response to the wake's clock perception
    let inbox = Channel.CreateUnbounded<Sender * Block list>()
    inbox.Writer.Complete() // no inbound at all: the ONLY thing that can schedule the loop here is the due wake
    (Loop.run (env dir mind faces (tools "ok")) inbox.Reader s0 0).Wait() // fires the wake, then exits on the closed inbox
    Expect.contains (said) ("back, as I meant to be") "should contain" // the armed wake caused the loop to think
    Expect.isEmpty (Store.readWakes dir) "should be empty"              // ...and it fired exactly once (disarmed)

let ``the loop reports a live status snapshot for the status built-in`` () =
    let dir = tmpDir ()
    let captured = ref RuntimeStatus.empty
    let _, _, f = recordingFaces ()
    let e = { env dir (mindReturning [ reply "hi" [] ]) f (tools "ok") with report = (fun rs -> captured.Value <- rs) }
    (Loop.drive e s0 0 [ Perceived(msg "hello") ]).Result |> ignore
    Expect.isTrue (captured.Value.watermark > 0) "should hold" // a turn committed (the perceived + the reply)
    Expect.isTrue (captured.Value.atRest) "should hold"        // the loop rested at the end — nothing in flight

// ================= persistence gaps: store lock · per-event ts · loud corruption =================

let ``the store lock allows one holder, refuses a second, and frees on release`` () =
    let dir = tmpDir ()
    match Store.acquireLock dir with
    | None -> failwith "the first lock must succeed"
    | Some l1 ->
        Expect.isTrue (Option.isNone (Store.acquireLock dir)) ("a second process must be refused while the first holds it")
        l1.Dispose()
        match Store.acquireLock dir with
        | Some l2 -> l2.Dispose() // freed → re-acquirable
        | None -> failwith "the lock must be re-acquirable after release"

let ``a ledger record carries the per-event timestamp`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 1_700_000_000_000L (Perceived(msg "hi"))
    match Store.readLedgerAfter dir 0 with
    | [ r ] -> Expect.equal (r.ts) (1_700_000_000_000L) "should be equal"
    | other -> failwithf "expected one record, got %d" (List.length other)

let ``a complete but unparseable ledger record fails loudly — never silently dropped (no lost turn)`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Perceived(msg "hi"))
    setEventJson dir 1 "{\"Case\":\"Nonsense\"}"
    Expect.throws (fun () -> Store.readLedgerAfter dir 0 |> ignore) "an unknown event case must fail loudly, never be silently dropped"

let tests =
    testList "Galatea.Runtime.UnitTests" [
        testList "unit" [
            testCase "each Event kind round-trips through JSON" ``each Event kind round-trips through JSON``
            testCase "a Perceived carrying an image Blob round-trips through the ledger JSON" ``a Perceived carrying an image Blob round-trips through the ledger JSON``
            testCase "a rich State round-trips through JSON — the awaiting set included" ``a rich State round-trips through JSON — the awaiting set included``
            testCase "an old snapshot carrying the now-removed 'active' field still recovers — field-drop is forward-safe" ``an old snapshot carrying the now-removed 'active' field still recovers — field-drop is forward-safe``
            testCase "each Effect kind round-trips through JSON" ``each Effect kind round-trips through JSON``
            testCase "each OutboxStatus round-trips — Held survives the durable form" ``each OutboxStatus round-trips — Held survives the durable form``
        ]
        testList "integration" [
            testCase "state.sqlite is created as the authoritative structured store" ``state.sqlite is created as the authoritative structured store``
            testCase "init refuses a legacy file-backed authority instead of creating an empty SQLite store" ``init refuses a legacy file-backed authority instead of creating an empty SQLite store``
            testCase "init refuses legacy file-backed authority even when state.sqlite also exists" ``init refuses legacy file-backed authority even when state.sqlite also exists``
            testCase "init refuses an empty state.sqlite instead of treating corruption as first boot" ``init refuses an empty state.sqlite instead of treating corruption as first boot``
            testCase "init refuses SQLite WAL sidecars before opening the authority" ``init refuses SQLite WAL sidecars before opening the authority``
            testCase "init refuses a SQLite authority missing required schema" ``init refuses a SQLite authority missing required schema``
            testCase "init refuses schema without the required primary keys" ``init refuses schema without the required primary keys``
            testCase "init refuses schema without required not null constraints" ``init refuses schema without required not null constraints``
            testCase "init refuses schema without required check constraints" ``init refuses schema without required check constraints``
            testCase "init refuses fake check constraints that do not express the v1 invariant" ``init refuses fake check constraints that do not express the v1 invariant``
            testCase "init accepts equivalent check constraint formatting" ``init accepts equivalent check constraint formatting``
            testCase "init accepts mixed-case equivalent schema identifiers" ``init accepts mixed-case equivalent schema identifiers``
            testCase "event append then readLedgerAfter returns only events past the watermark" ``event append then readLedgerAfter returns only events past the watermark``
            testCase "snapshot writes and reads back with its watermark" ``snapshot writes and reads back with its watermark``
            testCase "a present-but-corrupt snapshot fails loudly — never a silent None that would replay from zero" ``a present-but-corrupt snapshot fails loudly — never a silent None that would replay from zero``
            testCase "readLedgerAfter fails loudly on a missing event seq" ``readLedgerAfter fails loudly on a missing event seq``
            testCase "readSnapshot fails loudly when its watermark exceeds the event record" ``readSnapshot fails loudly when its watermark exceeds the event record``
            testCase "readLedgerAfter validates the whole event sequence even when the watermark skips past a gap" ``readLedgerAfter validates the whole event sequence even when the watermark skips past a gap``
            testCase "init refuses event payload corruption" ``init refuses event payload corruption``
            testCase "init refuses snapshot payload corruption" ``init refuses snapshot payload corruption``
            testCase "init refuses outbox payload corruption" ``init refuses outbox payload corruption``
            testCase "init refuses invalid stored outbox status" ``init refuses invalid stored outbox status``
            testCase "init refuses snapshot watermark corruption" ``init refuses snapshot watermark corruption``
            testCase "init refuses outbox id and stored order mismatch" ``init refuses outbox id and stored order mismatch``
            testCase "init refuses outbox rows whose event seq does not exist" ``init refuses outbox rows whose event seq does not exist``
            testCase "init refuses non-canonical outbox ids" ``init refuses non-canonical outbox ids``
            testCase "outbox insert is idempotent — never resets an existing entry's status" ``outbox insert is idempotent — never resets an existing entry's status``
            testCase "readOutbox returns entries in (seq, index) emission order, not filesystem order" ``readOutbox returns entries in (seq, index) emission order, not filesystem order``
            testCase "structured store writes do not create legacy file artifacts" ``structured store writes do not create legacy file artifacts``
            testCase "structured store does not leave SQLite WAL sidecars as extra authority files" ``structured store does not leave SQLite WAL sidecars as extra authority files``
            testCase "pruneCompleted deletes only Done entries at-or-below the watermark" ``pruneCompleted deletes only Done entries at-or-below the watermark``
            testCase "armWake / readWakes round-trip, sorted; arming is idempotent by Instant" ``armWake / readWakes round-trip, sorted; arming is idempotent by Instant``
            testCase "disarmWake removes one occasion, others remain; an absent disarm is a no-op" ``disarmWake removes one occasion, others remain; an absent disarm is a no-op``
            testCase "commit appends the event, snapshots state', and stages every effect to the outbox" ``commit appends the event, snapshots state', and stages every effect to the outbox``
            testCase "commit stages a memory-tool call to the outbox like any other Invoke (at-least-once, not committed-with-the-fold)" ``commit stages a memory-tool call to the outbox like any other Invoke (at-least-once, not committed-with-the-fold)``
            testCase "recover on genesis returns the genesis state at watermark 0" ``recover on genesis returns the genesis state at watermark 0``
            testCase "recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)" ``recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)``
            testCase "recover preserves a Started outbox entry — re-staging never resets it" ``recover preserves a Started outbox entry — re-staging never resets it``
            testCase "recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)" ``recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)``
            testCase "deterministic effect ids: a re-folded tail re-emits the SAME outbox ids — no duplicate outbox entries" ``deterministic effect ids: a re-folded tail re-emits the SAME outbox ids — no duplicate outbox entries``
            testCase "the loop lives: a perceived stimulus drives a full turn to an expressed reply, then rest" ``the loop lives: a perceived stimulus drives a full turn to an expressed reply, then rest``
            testCase "the profile is furnished into the frame, unconditionally, beside the constitution" ``the profile is furnished into the frame, unconditionally, beside the constitution``
            testCase "a reply's reasoning is carried onto its Assistant turn in the recent tail" ``a reply's reasoning is carried onto its Assistant turn in the recent tail``
            testCase "a mind fault: the model says nothing fabricated; the shell surfaces a system notice" ``a mind fault: the model says nothing fabricated; the shell surfaces a system notice``
            testCase "a tool call round-trips: think -> Invoke -> Answered -> re-think -> reply, and the model sees the tool result" ``a tool call round-trips: think -> Invoke -> Answered -> re-think -> reply, and the model sees the tool result``
            testCase "a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the Result)" ``a resolved tool result survives a restart in the recent tail (rehydrate re-attributes the Result)``
            testCase "a tool result's content survives a restart even when the window trimmed its Call (attribution degrades gracefully)" ``a tool result's content survives a restart even when the window trimmed its Call (attribution degrades gracefully)``
            testCase "a thought's several tool calls dispatch concurrently, not serially" ``a thought's several tool calls dispatch concurrently, not serially``
            testCase "the recent tail carries the conversation just had (a User turn then an Assistant turn)" ``the recent tail carries the conversation just had (a User turn then an Assistant turn)``
            testCase "an absorbed (duplicate) Answered is neither journaled nor rendered — at-least-once redrive can't duplicate the record" ``an absorbed (duplicate) Answered is neither journaled nor rendered — at-least-once redrive can't duplicate the record``
            testCase "the loop drops the oldest from the view by recency — no runtime summary, lossless underneath" ``the loop drops the oldest from the view by recency — no runtime summary, lossless underneath``
            testCase "the view is char-bounded, not turn-count-capped — a big budget holds far more than the old 64-turn cap" ``the view is char-bounded, not turn-count-capped — a big budget holds far more than the old 64-turn cap``
            testCase "the loop signals near-overflow once when the tail fills — a substrate Perceived the model may checkpoint" ``the loop signals near-overflow once when the tail fills — a substrate Perceived the model may checkpoint``
            testCase "the near-overflow signal re-fires over a sustained-full burst, not just once" ``the near-overflow signal re-fires over a sustained-full burst, not just once``
            testCase "the near-overflow signal does not storm during a tool cascade — watermark rate-limited" ``the near-overflow signal does not storm during a tool cascade — watermark rate-limited``
            testCase "a turn whose call is still awaited survives the char-trim, so a parallel result keeps its tool attribution" ``a turn whose call is still awaited survives the char-trim, so a parallel result keeps its tool attribution``
            testCase "a hung port times out into an honest inability — the runtime never freezes" ``a hung port times out into an honest inability — the runtime never freezes``
            testCase "a hung tool times out into an attributed refusal — the runtime never freezes" ``a hung tool times out into an attributed refusal — the runtime never freezes``
            testCase "a tool slower than the think timeout still completes — the invoke backstop is separate and generous" ``a tool slower than the think timeout still completes — the invoke backstop is separate and generous``
            testCase "a dispatched-but-unjournaled result is recovered and the turn completes, not stranded" ``a dispatched-but-unjournaled result is recovered and the turn completes, not stranded``
            testCase "run drives inbox messages to replies and shuts down cleanly on a closed inbox" ``run drives inbox messages to replies and shuts down cleanly on a closed inbox``
            testCase "a committed clock perception disarms the now-due wakes (post-commit), leaving future ones armed" ``a committed clock perception disarms the now-due wakes (post-commit), leaving future ones armed``
            testCase "run fires a due armed wake as a clock perception (fire-late), then disarms it" ``run fires a due armed wake as a clock perception (fire-late), then disarms it``
            testCase "the loop reports a live status snapshot for the status built-in" ``the loop reports a live status snapshot for the status built-in``
            testCase "the store lock allows one holder, refuses a second, and frees on release" ``the store lock allows one holder, refuses a second, and frees on release``
            testCase "a ledger record carries the per-event timestamp" ``a ledger record carries the per-event timestamp``
            testCase "a complete but unparseable ledger record fails loudly — never silently dropped (no lost turn)" ``a complete but unparseable ledger record fails loudly — never silently dropped (no lost turn)``
        ]
    ]
