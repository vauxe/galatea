module Galatea.Runtime.StoreTests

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
open Galatea.Runtime.UnitTestSupport


let ``state.sqlite is created as the authoritative structured store`` () =
    let dir = tmpDir ()
    Expect.isTrue (File.Exists(Store.statePath dir)) "state.sqlite should exist"
    Expect.isFalse (File.Exists(Path.Combine(dir, "ledger.jsonl"))) "file-backed ledger artifact should not exist"
    Expect.isFalse (File.Exists(Path.Combine(dir, "snapshot.json"))) "file-backed snapshot artifact should not exist"
    Expect.isFalse (Directory.Exists(Path.Combine(dir, "outbox"))) "file-backed outbox directory should not exist"
    Expect.isFalse (Directory.Exists(Path.Combine(dir, "wakes"))) "file-backed wakes directory should not exist"

let ``init refuses a file-backed authority instead of creating an empty SQLite store`` () =
    let dir = rawTmpDir ()
    Directory.CreateDirectory dir |> ignore
    File.WriteAllText(Path.Combine(dir, "ledger.jsonl"), "{}")
    Expect.throws (fun () -> Store.init dir) "file-backed authority must not be silently replaced by state.sqlite"

let ``init refuses file-backed authority even when state.sqlite also exists`` () =
    let dir = tmpDir ()
    File.WriteAllText(Path.Combine(dir, "ledger.jsonl"), "{}")
    Expect.throws (fun () -> Store.init dir) "coexisting file-backed and SQLite authorities must fail loudly"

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
    Store.appendEvent dir 1 0L (Input(Sender "clock", [ Text "tick" ]))
    Store.appendEvent dir 2 0L (Input(msg "a"))
    Expect.equal ((Store.readLedgerAfter dir 0).Length) (2) "should be equal"
    Expect.equal (Store.readLedgerAfter dir 1 |> List.map (fun r -> r.seq)) ([ 2 ]) "should be equal"

let ``snapshot writes and reads back with its watermark`` () =
    let dir = tmpDir ()

    for i in 1..5 do
        Store.appendEvent dir i 0L (Input(msg (string i)))

    Store.writeSnapshot dir 5 { s0 with callOwed = true }

    match Store.readSnapshot dir with
    | Some s ->
        Expect.equal (s.watermark) (5) "should be equal"
        Expect.isTrue (s.state.callOwed) "should hold"
    | None -> failwith "no snapshot"

let ``a present-but-corrupt snapshot fails loudly — never a silent None that would replay from zero`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Input(msg "hi"))
    Store.writeSnapshot dir 1 s0
    setSnapshotJson dir "{ corrupt -- not valid json"

    let threw =
        try
            Store.readSnapshot dir |> ignore
            false
        with _ ->
            true

    Expect.isTrue
        (threw)
        ("a corrupt snapshot must fail loudly, not degrade to None (which would re-stage and redrive every pruned command)")

let ``snapshot state with pending calls but no owed model step fails loudly`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Input(msg "hi"))
    Store.writeSnapshot dir 1 s0

    let impossible =
        { callOwed = false
          pendingToolCalls = Set.ofList [ ToolCallId(1, 0) ] }

    setSnapshotJson dir (Json.serialize impossible)

    Expect.throws
        (fun () -> Store.readSnapshot dir |> ignore)
        "a snapshot that would strand a completed tool join must fail loudly"

    Expect.throws (fun () -> Store.writeSnapshot dir 1 impossible) "the writer should reject the same impossible state"

let ``readLedgerAfter fails loudly on a missing event seq`` () =
    let dir = tmpDir ()

    for i in 1..3 do
        Store.appendEvent dir i 0L (Input(msg (string i)))

    deleteEvent dir 2

    Expect.throws
        (fun () -> Store.readLedgerAfter dir 0 |> ignore)
        "a gap in the append-only event ledger must fail loudly"

let ``readSnapshot fails loudly when its watermark exceeds the event ledger`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Input(msg "one"))
    Store.writeSnapshot dir 1 s0
    setSnapshotWatermark dir 2
    Expect.throws (fun () -> Store.readSnapshot dir |> ignore) "an impossible snapshot watermark must fail loudly"

let ``readLedgerAfter validates the whole event sequence even when the watermark skips past a gap`` () =
    let dir = tmpDir ()

    for i in 1..3 do
        Store.appendEvent dir i 0L (Input(msg (string i)))

    deleteEvent dir 2
    Expect.throws (fun () -> Store.readLedgerAfter dir 2 |> ignore) "a high watermark must not hide an earlier gap"

let ``init refuses event payload corruption`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Input(msg "one"))
    setEventJson dir 1 "{\"Case\":\"Nonsense\"}"
    Expect.throws (fun () -> Store.init dir) "event payload corruption must fail at init"

let ``init refuses snapshot payload corruption`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Input(msg "one"))
    Store.writeSnapshot dir 1 s0
    setSnapshotJson dir "{ corrupt -- not valid json"
    Expect.throws (fun () -> Store.init dir) "snapshot payload corruption must fail at init"

let ``init refuses outbox payload corruption`` () =
    let dir = tmpDir ()
    appendEvents dir 1

    Store.putOutboxIfAbsent
        dir
        { id = "1:0"
          command = CallTool(ToolCallId(0, 1), ToolName "t", Args "")
          status = Queued }

    setOutboxCommandJson dir "1:0" "{\"Case\":\"Nonsense\"}"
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
            CREATE TABLE outbox(id TEXT, seq INTEGER NOT NULL, idx INTEGER NOT NULL, command_json TEXT NOT NULL, status TEXT NOT NULL);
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
            CREATE TABLE outbox(id TEXT PRIMARY KEY, seq INTEGER, idx INTEGER, command_json TEXT, status TEXT CHECK(status IN('Queued','Started','Done')));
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
            CREATE TABLE outbox(id TEXT NOT NULL PRIMARY KEY, seq INTEGER NOT NULL, idx INTEGER NOT NULL, command_json TEXT NOT NULL, status TEXT NOT NULL);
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
            CREATE TABLE outbox(id TEXT NOT NULL PRIMARY KEY, seq INTEGER NOT NULL, idx INTEGER NOT NULL, command_json TEXT NOT NULL, status TEXT NOT NULL CHECK(status <> 'Bogus'));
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
            CREATE TABLE outbox(id TEXT NOT NULL PRIMARY KEY, seq INTEGER NOT NULL, idx INTEGER NOT NULL, command_json TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN('Queued','Started','Done')));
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
            CREATE TABLE Outbox(Id TEXT NOT NULL PRIMARY KEY, Seq INTEGER NOT NULL, Idx INTEGER NOT NULL, Command_Json TEXT NOT NULL, Status TEXT NOT NULL CHECK(Status IN('Queued','Started','Done')));
            CREATE TABLE Wakes(Ms INTEGER PRIMARY KEY);
            CREATE TABLE Metadata(Key TEXT NOT NULL PRIMARY KEY, Value TEXT NOT NULL);
            INSERT INTO Metadata(Key, Value) VALUES ('schema_version', '1');
            """

        cmd.ExecuteNonQuery() |> ignore

    Store.init dir


let ``init refuses invalid stored outbox status`` () =
    let dir = tmpDir ()
    appendEvents dir 1

    Store.putOutboxIfAbsent
        dir
        { id = "1:0"
          command = CallTool(ToolCallId(0, 1), ToolName "t", Args "")
          status = Queued }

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
    Store.appendEvent dir 1 0L (Input(msg "one"))
    Store.writeSnapshot dir 1 s0
    setSnapshotWatermark dir 2
    Expect.throws (fun () -> Store.init dir) "snapshot watermark corruption must fail at init"

let ``init refuses outbox id and stored order mismatch`` () =
    let dir = tmpDir ()
    appendEvents dir 2

    Store.putOutboxIfAbsent
        dir
        { id = "2:0"
          command = CallTool(ToolCallId(0, 1), ToolName "t", Args "")
          status = Done }

    setOutboxStoredOrder dir "2:0" 1 0
    Expect.throws (fun () -> Store.init dir) "outbox id must match stored seq/index"

let ``init refuses outbox rows whose event seq does not exist`` () =
    let dir = tmpDir ()
    appendEvents dir 1
    insertRawOutbox dir "2:0" 2 0 (Json.serialize (CallTool(ToolCallId(0, 1), ToolName "t", Args ""))) "Queued"
    Expect.throws (fun () -> Store.init dir) "outbox seq beyond max event seq must fail at init"

let ``init refuses non-canonical outbox ids`` () =
    let dir = tmpDir ()
    appendEvents dir 1
    insertRawOutbox dir "01:0" 1 0 (Json.serialize (CallTool(ToolCallId(0, 1), ToolName "t", Args ""))) "Queued"
    Expect.throws (fun () -> Store.init dir) "outbox ids must be canonical seq:index keys"

let ``outbox insert is idempotent — never resets an existing entry's status`` () =
    let dir = tmpDir ()
    appendEvents dir 1

    let e =
        { id = "1:0"
          command = CallTool(ToolCallId(0, 1), ToolName "t", Args "")
          status = Queued }

    Store.putOutboxIfAbsent dir e
    Store.updateOutbox dir { e with status = Done }
    Store.putOutboxIfAbsent dir e // must NOT reset to Queued
    Expect.equal ((Store.readOutbox dir |> List.head).status) (Done) "should be equal"

let ``readOutbox returns entries in (seq, index) emission order, not filesystem order`` () =
    let dir = tmpDir ()
    appendEvents dir 10
    // insert out of order, including a multi-digit seq that would mis-sort lexically (10 before 2)
    for id in [ "1:1"; "1:0"; "10:0"; "2:0" ] do
        Store.putOutboxIfAbsent
            dir
            { id = id
              command = CallTool(ToolCallId(0, 1), ToolName "t", Args "")
              status = Queued }

    Expect.equal (Store.readOutbox dir |> List.map (fun e -> e.id)) ([ "1:0"; "1:1"; "2:0"; "10:0" ]) "should be equal"

let ``structured store writes do not create file-backed authority artifacts`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Input(msg "x"))
    Store.writeSnapshot dir 1 s0

    Store.putOutboxIfAbsent
        dir
        { id = "1:0"
          command = CallTool(ToolCallId(0, 1), ToolName "t", Args "")
          status = Queued }

    Store.armWake dir (Instant 1000L)
    Expect.isFalse (File.Exists(Path.Combine(dir, "ledger.jsonl"))) "file-backed ledger artifact should not exist"
    Expect.isFalse (File.Exists(Path.Combine(dir, "snapshot.json"))) "file-backed snapshot artifact should not exist"
    Expect.isFalse (Directory.Exists(Path.Combine(dir, "outbox"))) "file-backed outbox directory should not exist"
    Expect.isFalse (Directory.Exists(Path.Combine(dir, "wakes"))) "file-backed wakes directory should not exist"

let ``structured store does not leave SQLite WAL sidecars as extra authority files`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Input(msg "x"))
    Store.writeSnapshot dir 1 s0
    Store.armWake dir (Instant 1000L)
    Expect.isFalse (File.Exists(Store.statePath dir + "-wal")) "WAL sidecar should not exist"
    Expect.isFalse (File.Exists(Store.statePath dir + "-shm")) "WAL shared-memory sidecar should not exist"

let ``pruneCompleted deletes only Done entries at-or-below the watermark`` () =
    let dir = tmpDir ()
    appendEvents dir 2

    let mk id =
        { id = id
          command = CallTool(ToolCallId(0, 1), ToolName "t", Args "")
          status = Queued }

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

    for ms in [ 1L; 2L; 3L ] do
        Store.armWake dir (Instant ms)

    Store.disarmWake dir (Instant 2L)
    Expect.equal (Store.readWakes dir) ([ Instant 1L; Instant 3L ]) "should be equal"
    Store.disarmWake dir (Instant 99L) // absent — a no-op, never throws
    Expect.equal (Store.readWakes dir) ([ Instant 1L; Instant 3L ]) "should be equal"

let private owed = { State.initial with callOwed = true } // a model step owed — folding a Reply from it stages its tool calls

// ================= commit =================

let ``commit appends the event, snapshots state', and stages every command to the outbox`` () =
    let dir = tmpDir ()
    let ev = Reply([ ToolCall(ToolCallId(0, 1), ToolName "t", Args "") ], None)
    let state', commands = Decide.decide owed ev // commands = [ its CallTool ]
    let seq = Persistence.commit dir 0 0L ev state' commands
    Expect.equal (seq) (1) "should be equal"
    Expect.equal ((Store.readLedgerAfter dir 0).Length) (1) "should be equal"
    Expect.equal (Store.readSnapshot dir |> Option.map (fun s -> s.watermark)) (Some 1) "should be equal"
    Expect.equal ((Store.readOutbox dir).Length) (commands.Length) "should be equal"

let ``commit stages a memory-tool call to the outbox like any other CallTool (at-least-once, not committed-with-the-fold)``
    ()
    =
    let dir = tmpDir ()
    // a reply that calls the `remember` memory tool: it stages as a CallTool, identical to any other tool — memory is a
    // tool behind CallTool, never a special command the fold commits with it.
    let reply =
        Reply([ ToolCall(ToolCallId(0, 1), ToolName "remember", Args "{}") ], None)

    let s2, e2 = Decide.decide owed reply
    Persistence.commit dir 0 0L reply s2 e2 |> ignore
    let outbox = Store.readOutbox dir
    Expect.equal (outbox.Length) (1) "should be equal"

    Expect.isTrue
        (outbox
         |> List.exists (fun e ->
             match e.command with
             | CallTool(_, ToolName "remember", _) -> true
             | _ -> false))
        "should hold"

// ================= recovery (the kill -9 story) =================

let private genesis () = s0

let ``recover on genesis returns the genesis state at watermark 0`` () =
    let dir = tmpDir ()
    let wm, st = Persistence.recover dir genesis
    Expect.equal (wm) (0) "should be equal"
    Expect.equal (st) (s0) "should be equal"

let ``recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)`` () =
    let dir = tmpDir ()
    let ev1 = Input(msg "a")
    let s1, e1 = Decide.decide s0 ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore // full commit → snapshot at 1
    // fold 2: simulate kill -9 AFTER the ledger append, BEFORE the snapshot
    let ev2 = Input(msg "b")
    let s2, _ = Decide.decide s1 ev2
    Store.appendEvent dir 2 0L ev2 // event durable; snapshot still at 1
    let wm, st = Persistence.recover dir genesis
    Expect.equal (wm) (2) "should be equal" // tail re-folded
    Expect.equal (st) (s2) "should be equal" // state rebuilt to include fold 2 — nothing lost

let ``recover preserves a Started outbox entry — re-staging never resets it`` () =
    let dir = tmpDir ()
    let ev1 = Reply([ ToolCall(ToolCallId(0, 1), ToolName "t", Args "") ], None)
    let s1, e1 = Decide.decide owed ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore

    Store.updateOutbox
        dir
        { (Store.readOutbox dir |> List.head) with
            status = Started }

    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Expect.equal ((Store.readOutbox dir |> List.head).status) (Started) "should be equal" // re-staging never resets it

let ``recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)`` () =
    let dir = tmpDir ()
    let ev1 = Reply([ ToolCall(ToolCallId(0, 1), ToolName "t", Args "") ], None)
    let s1, e1 = Decide.decide owed ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore

    Store.updateOutbox
        dir
        { (Store.readOutbox dir |> List.head) with
            status = Done } // the dispatcher ran it

    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Expect.equal ((Store.readOutbox dir |> List.head).status) (Done) "should be equal" // re-emitting on replay preserves Done

let ``deterministic command ids: a re-folded tail re-emits the SAME outbox ids — no duplicate outbox entries`` () =
    let dir = tmpDir ()
    let ev1 = Reply([ ToolCall(ToolCallId(0, 1), ToolName "t", Args "") ], None)
    let s1, e1 = Decide.decide owed ev1
    Persistence.commit dir 0 0L ev1 s1 e1 |> ignore // stages "1:0" (its CallTool)
    let before = Store.readOutbox dir |> List.length
    Store.writeSnapshot dir 0 s0 // roll back so recovery re-folds fold 1
    Persistence.recover dir genesis |> ignore
    Expect.equal (Store.readOutbox dir |> List.length) (before) "should be equal" // same id re-staged → idempotent, count unchanged

// ================= persistence gaps: store lock · per-event ts · loud corruption =================

let ``the store lock allows one holder, refuses a second, and frees on release`` () =
    let dir = tmpDir ()

    match Store.acquireLock dir with
    | None -> failwith "the first lock must succeed"
    | Some l1 ->
        Expect.isTrue
            (Option.isNone (Store.acquireLock dir))
            ("a second process must be refused while the first holds it")

        l1.Dispose()

        match Store.acquireLock dir with
        | Some l2 -> l2.Dispose() // freed → re-acquirable
        | None -> failwith "the lock must be re-acquirable after release"

let ``a ledger event carries the per-event timestamp`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 1_700_000_000_000L (Input(msg "hi"))

    match Store.readLedgerAfter dir 0 with
    | [ r ] -> Expect.equal (r.ts) (1_700_000_000_000L) "should be equal"
    | other -> failwithf "expected one ledger event, got %d" (List.length other)

let ``a complete but unparseable ledger event fails loudly — never silently dropped (no lost message)`` () =
    let dir = tmpDir ()
    Store.appendEvent dir 1 0L (Input(msg "hi"))
    setEventJson dir 1 "{\"Case\":\"Nonsense\"}"

    Expect.throws
        (fun () -> Store.readLedgerAfter dir 0 |> ignore)
        "an unknown event case must fail loudly, never be silently dropped"


let tests =
    testList
        "Galatea.Runtime.StoreTests"
        [ testList
              "integration"
              [ testCase
                    "state.sqlite is created as the authoritative structured store"
                    ``state.sqlite is created as the authoritative structured store``
                testCase
                    "init refuses a file-backed authority instead of creating an empty SQLite store"
                    ``init refuses a file-backed authority instead of creating an empty SQLite store``
                testCase
                    "init refuses file-backed authority even when state.sqlite also exists"
                    ``init refuses file-backed authority even when state.sqlite also exists``
                testCase
                    "init refuses an empty state.sqlite instead of treating corruption as first boot"
                    ``init refuses an empty state.sqlite instead of treating corruption as first boot``
                testCase
                    "init refuses SQLite WAL sidecars before opening the authority"
                    ``init refuses SQLite WAL sidecars before opening the authority``
                testCase
                    "init refuses a SQLite authority missing required schema"
                    ``init refuses a SQLite authority missing required schema``
                testCase
                    "event append then readLedgerAfter returns only events past the watermark"
                    ``event append then readLedgerAfter returns only events past the watermark``
                testCase
                    "snapshot writes and reads back with its watermark"
                    ``snapshot writes and reads back with its watermark``
                testCase
                    "a present-but-corrupt snapshot fails loudly — never a silent None that would replay from zero"
                    ``a present-but-corrupt snapshot fails loudly — never a silent None that would replay from zero``
                testCase
                    "snapshot state with pending calls but no owed model step fails loudly"
                    ``snapshot state with pending calls but no owed model step fails loudly``
                testCase
                    "readLedgerAfter fails loudly on a missing event seq"
                    ``readLedgerAfter fails loudly on a missing event seq``
                testCase
                    "readSnapshot fails loudly when its watermark exceeds the event ledger"
                    ``readSnapshot fails loudly when its watermark exceeds the event ledger``
                testCase
                    "readLedgerAfter validates the whole event sequence even when the watermark skips past a gap"
                    ``readLedgerAfter validates the whole event sequence even when the watermark skips past a gap``
                testCase "init refuses event payload corruption" ``init refuses event payload corruption``
                testCase "init refuses snapshot payload corruption" ``init refuses snapshot payload corruption``
                testCase "init refuses outbox payload corruption" ``init refuses outbox payload corruption``
                testCase
                    "init refuses schema without the required primary keys"
                    ``init refuses schema without the required primary keys``
                testCase
                    "init refuses schema without required not null constraints"
                    ``init refuses schema without required not null constraints``
                testCase
                    "init refuses schema without required check constraints"
                    ``init refuses schema without required check constraints``
                testCase
                    "init refuses fake check constraints that do not express the v1 invariant"
                    ``init refuses fake check constraints that do not express the v1 invariant``
                testCase
                    "init accepts equivalent check constraint formatting"
                    ``init accepts equivalent check constraint formatting``
                testCase
                    "init accepts mixed-case equivalent schema identifiers"
                    ``init accepts mixed-case equivalent schema identifiers``
                testCase "init refuses invalid stored outbox status" ``init refuses invalid stored outbox status``
                testCase "init refuses snapshot watermark corruption" ``init refuses snapshot watermark corruption``
                testCase
                    "init refuses outbox id and stored order mismatch"
                    ``init refuses outbox id and stored order mismatch``
                testCase
                    "init refuses outbox rows whose event seq does not exist"
                    ``init refuses outbox rows whose event seq does not exist``
                testCase "init refuses non-canonical outbox ids" ``init refuses non-canonical outbox ids``
                testCase
                    "outbox insert is idempotent — never resets an existing entry's status"
                    ``outbox insert is idempotent — never resets an existing entry's status``
                testCase
                    "readOutbox returns entries in (seq, index) emission order, not filesystem order"
                    ``readOutbox returns entries in (seq, index) emission order, not filesystem order``
                testCase
                    "structured store writes do not create file-backed authority artifacts"
                    ``structured store writes do not create file-backed authority artifacts``
                testCase
                    "structured store does not leave SQLite WAL sidecars as extra authority files"
                    ``structured store does not leave SQLite WAL sidecars as extra authority files``
                testCase
                    "pruneCompleted deletes only Done entries at-or-below the watermark"
                    ``pruneCompleted deletes only Done entries at-or-below the watermark``
                testCase
                    "armWake / readWakes round-trip, sorted; arming is idempotent by Instant"
                    ``armWake / readWakes round-trip, sorted; arming is idempotent by Instant``
                testCase
                    "disarmWake removes one occasion, others remain; an absent disarm is a no-op"
                    ``disarmWake removes one occasion, others remain; an absent disarm is a no-op``
                testCase
                    "commit appends the event, snapshots state', and stages every command to the outbox"
                    ``commit appends the event, snapshots state', and stages every command to the outbox``
                testCase
                    "commit stages a memory-tool call to the outbox like any other CallTool (at-least-once, not committed-with-the-fold)"
                    ``commit stages a memory-tool call to the outbox like any other CallTool (at-least-once, not committed-with-the-fold)``
                testCase
                    "recover on genesis returns the genesis state at watermark 0"
                    ``recover on genesis returns the genesis state at watermark 0``
                testCase
                    "recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)"
                    ``recover replays a committed-but-not-yet-snapshotted tail (crash between append and snapshot)``
                testCase
                    "recover preserves a Started outbox entry — re-staging never resets it"
                    ``recover preserves a Started outbox entry — re-staging never resets it``
                testCase
                    "recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)"
                    ``recover does not reset an already-done outbox entry (idempotent redrive, at-least-once)``
                testCase
                    "deterministic command ids: a re-folded tail re-emits the SAME outbox ids — no duplicate outbox entries"
                    ``deterministic command ids: a re-folded tail re-emits the SAME outbox ids — no duplicate outbox entries``
                testCase
                    "the store lock allows one holder, refuses a second, and frees on release"
                    ``the store lock allows one holder, refuses a second, and frees on release``
                testCase
                    "a ledger event carries the per-event timestamp"
                    ``a ledger event carries the per-event timestamp``
                testCase
                    "a complete but unparseable ledger event fails loudly — never silently dropped (no lost message)"
                    ``a complete but unparseable ledger event fails loudly — never silently dropped (no lost message)`` ] ]
