module Galatea.Runtime.StoreTests

open System
open System.IO
open System.Text.Json.Nodes
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Runtime.UnitTestSupport
open Microsoft.Data.Sqlite

let private tableNames dir =
    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name;"
    use reader = command.ExecuteReader()
    let names = ResizeArray<string>()

    while reader.Read() do
        names.Add(reader.GetString 0)

    Set.ofSeq names

let private tableColumns dir table =
    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- sprintf "PRAGMA table_info(%s);" table
    use reader = command.ExecuteReader()
    let names = ResizeArray<string>()

    while reader.Read() do
        names.Add(reader.GetString 1)

    Set.ofSeq names

let private indexNames dir =
    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT name FROM sqlite_master WHERE type='index' ORDER BY name;"
    use reader = command.ExecuteReader()
    let names = ResizeArray<string>()

    while reader.Read() do
        names.Add(reader.GetString 0)

    Set.ofSeq names

let private queryPlan dir sql =
    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "EXPLAIN QUERY PLAN " + sql
    use reader = command.ExecuteReader()
    let details = ResizeArray<string>()

    while reader.Read() do
        details.Add(reader.GetString 3)

    List.ofSeq details

let private metadataValue dir key =
    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT value FROM metadata WHERE key=@key;"
    command.Parameters.AddWithValue("@key", key) |> ignore
    command.ExecuteScalar()

let private executeSql dir sql =
    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteNonQuery() |> ignore

let private returnedMayStillRun content =
    let observation =
        MayStillRun(DispatchedEffectOutcome.Returned { content = content })

    EffectObservation.outcome observation, observation

let private replaceJsonProperty (raw: string) (name: string) (serializedValue: string) =
    let fields = JsonNode.Parse(raw).AsObject()
    fields[name] <- JsonNode.Parse(serializedValue)
    fields.ToJsonString()

let private modelAttempt id basedOn =
    { id = id
      basedOn = basedOn
      frameDigest = Digest "frame"
      binding = modelBinding
      toolActivation = toolActivation
      admissionCapacityUnits = 1000
      progress = ModelAttemptProgress.Open }

let private acceptCallFreeReply () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore
    let attempt = modelAttempt "model-1" state1.head
    Store.openModelAttempt dir attempt
    let parts = []
    let state2 = accepted state1 (Reply parts)
    Store.acceptModelReply dir attempt.id 1001L parts state2 None |> ignore
    dir, attempt

let private acceptToolReply dir (definitions: ToolDefinition list) =
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore
    Store.openModelAttempt dir (modelAttempt "model-1" state1.head)
    let args = ToolArgs "{}"

    let parts =
        definitions
        |> List.map (fun definition -> ReplyPart.ToolCall(definition.contract, args))

    let state2 = accepted state1 (Reply parts)
    Store.acceptModelReply dir "model-1" 1001L parts state2 None |> ignore
    state2, args

let private effectAttempt callId (definition: ToolDefinition) args : EffectAttempt =
    let (ToolName name) = definition.tool

    { call =
        { id = callId
          contract = definition.contract
          args = args }
      implementationDigest = Digest("implementation:" + name)
      activation = toolActivation
      progress = EffectAttemptProgress.Open }

let ``the only development schema separates semantic and operational records`` () =
    let dir = tmpDir ()
    let names = tableNames dir

    for required in
        [ "semantic_events"
          "snapshots"
          "inputs"
          "model_attempts"
          "effect_attempts"
          "deliveries"
          "provider_artifacts"
          "genesis"
          "authority_revisions"
          "catalog_revisions"
          "binding_sets"
          "catalog_bindings" ] do
        Expect.contains names required (required + " exists")

    Expect.isFalse (Set.contains "events" names) "the old mixed event table is gone"
    Expect.isFalse (Set.contains "outbox" names) "queued commands are derived, not a second authority"

    Expect.contains
        (tableColumns dir "model_attempts")
        "based_on"
        "the no-retry frontier is a relational key rather than hidden JSON"

    Expect.contains
        (tableColumns dir "model_attempts")
        "error"
        "mutable model progress is relational rather than duplicated in JSON"

    Expect.contains (tableColumns dir "effect_attempts") "reply_seq" "a tool call uses relational semantic coordinates"

    Expect.contains (tableColumns dir "effect_attempts") "call_index" "a tool call uses relational semantic coordinates"

    let snapshotColumns = tableColumns dir "snapshots"
    Expect.contains snapshotColumns "phase_json" "the snapshot stores phase beside its relational watermark"
    Expect.isFalse (Set.contains "state_json" snapshotColumns) "the semantic head has one durable representation"
    Expect.equal (metadataValue dir "schema_version") "1" "the store has one current, migration-free schema"

    Expect.equal
        (tableColumns dir "semantic_events")
        (set [ "seq"; "ts"; "event_json" ])
        "semantic history stores one authoritative event representation"

    Expect.equal
        (tableColumns dir "provider_artifacts")
        (set [ "reply_seq"; "artifact_digest"; "artifact_utf8_bytes"; "artifact" ])
        "artifact UTF-8 size and digest are bounded metadata rather than hidden inside the payload"

    let indexes = indexNames dir
    Expect.contains indexes "model_attempts_one_open" "the single-open-attempt invariant has a relational constraint"

    Expect.contains
        indexes
        "effect_attempts_one_blocking"
        "the single-blocking-effect invariant has a relational constraint"

    Expect.contains indexes "deliveries_pending" "pending delivery scans use a bounded partial index"

    let pendingPlan =
        queryPlan
            dir
            "SELECT m.id, m.based_on, m.status, m.error, m.reply_seq, m.attempt_json, d.seq, s.event_json FROM deliveries d LEFT JOIN semantic_events s ON s.seq=d.seq LEFT JOIN model_attempts m ON m.reply_seq=d.seq AND m.status='Accepted' WHERE d.status='Pending' ORDER BY d.seq;"

    Expect.isTrue
        (pendingPlan
         |> List.exists _.Contains("deliveries_pending", StringComparison.Ordinal))
        "the pending-delivery read uses the partial index"

let ``schema validation requires the complete current index shape`` () =
    let mirroredSnapshot = tmpDir ()
    executeSql mirroredSnapshot "ALTER TABLE snapshots RENAME COLUMN phase_json TO state_json;"

    Expect.throws
        (fun () -> Store.init mirroredSnapshot)
        "the current schema does not hide an incompatible mirrored snapshot layout"

    let unsupportedVersion = tmpDir ()
    executeSql unsupportedVersion "UPDATE metadata SET value='2' WHERE key='schema_version';"

    Expect.throws (fun () -> Store.init unsupportedVersion) "only the current schema version is accepted"

    let missingInvariant = tmpDir ()
    executeSql missingInvariant "DROP INDEX model_attempts_one_open;"
    Expect.throws (fun () -> Store.init missingInvariant) "an invariant-bearing index is part of the schema contract"

    let missingPerformanceIndex = tmpDir ()
    executeSql missingPerformanceIndex "DROP INDEX deliveries_pending;"

    Expect.throws
        (fun () -> Store.init missingPerformanceIndex)
        "the performance-only index is still part of the current schema shape"

    let hiddenArtifactMetadata = tmpDir ()

    executeSql
        hiddenArtifactMetadata
        "ALTER TABLE provider_artifacts RENAME COLUMN artifact_utf8_bytes TO artifact_size;"

    Expect.throws
        (fun () -> Store.init hiddenArtifactMetadata)
        "artifact payload bounds are part of the current schema shape"

    let malformedInvariant = tmpDir ()

    executeSql
        malformedInvariant
        "DROP INDEX model_attempts_one_open; CREATE INDEX model_attempts_one_open ON model_attempts(status);"

    Expect.throws
        (fun () -> Store.init malformedInvariant)
        "an index name cannot impersonate the unique partial constraint in the current schema"

let ``semantic history scans descend by exclusive sequence and retain tool attribution`` () =
    let dir = tmpDir ()
    let definition = contract "first"
    let state2, _ = acceptToolReply dir [ definition ]
    let callId = ToolCallId(state2.head, 0)
    let outcome = ToolOutcome.returned [ Text "done" ]
    let state3 = accepted state2 (ToolResolved(callId, outcome))

    Store.commitToolOutcomeWithoutEffect dir 1002L (ToolResolved(callId, outcome)) state3
    |> ignore

    let newest = Store.scanSemanticBefore dir None 1 1L

    Expect.sequenceEqual (newest.records |> List.map (_.record.sequence)) [ SemanticSeq 3L ] "newest first"

    Expect.equal
        newest.records.Head.tool
        (Some definition.tool)
        "a result page is attributed even when its reply is outside the page"

    Expect.isGreaterThan
        newest.materializedUtf8Bytes
        1L
        "one complete attributed history record is the indivisible progress unit"

    Expect.equal newest.nextBefore (Some(seq 3L)) "older history remains reachable after the indivisible record"

    let older =
        Store.scanSemanticBefore dir (Some(SemanticSeq 3L)) 2 (int64 Int32.MaxValue)

    Expect.sequenceEqual
        (older.records |> List.map (_.record.sequence))
        [ SemanticSeq 2L; SemanticSeq 1L ]
        "the cursor is exclusive"

let ``semantic history recall scan bounds bytes before materializing events`` () =
    let dir = tmpDir ()
    let definition = contract "first"
    let state2, _ = acceptToolReply dir [ definition ]
    let callId = ToolCallId(state2.head, 0)
    let outcome = ToolOutcome.returned [ Text "done" ]
    let state3 = accepted state2 (ToolResolved(callId, outcome))

    Store.commitToolOutcomeWithoutEffect dir 1002L (ToolResolved(callId, outcome)) state3
    |> ignore

    let prefix = Store.scanSemanticBefore dir None 2 (int64 Int32.MaxValue)

    Expect.sequenceEqual
        (prefix.records |> List.map (_.record.sequence))
        [ seq 3L; seq 2L ]
        "the measured prefix contains the newest two semantic events"

    executeSql dir "UPDATE semantic_events SET event_json='not-json' WHERE seq=1;"

    let bounded = Store.scanSemanticBefore dir None 64 prefix.materializedUtf8Bytes

    Expect.sequenceEqual
        (bounded.records |> List.map (_.record.sequence))
        [ seq 3L; seq 2L ]
        "the scan does not deserialize the first event outside its cumulative byte budget"

    Expect.equal bounded.nextBefore (Some(seq 2L)) "the omitted event remains reachable from the exclusive cursor"

    Expect.equal
        bounded.records.Head.tool
        (Some definition.tool)
        "tool attribution reuses the reply already inside the materialized prefix"

let ``reading an uninitialized directory does not create a store`` () =
    let dir =
        Path.Combine(Path.GetTempPath(), "galatea-uninitialized-" + Guid.NewGuid().ToString "N")

    Directory.CreateDirectory dir |> ignore

    Expect.throws (fun () -> Store.readWakes dir |> ignore) "a read cannot implicitly initialize an absent store"

    Expect.isFalse (File.Exists(Store.statePath dir)) "the failed read leaves no empty database behind"

    Store.init dir
    Expect.isTrue (File.Exists(Store.statePath dir)) "explicit initialization remains the sole store creator"

let ``initialization completes an existing empty database`` () =
    let dir =
        Path.Combine(Path.GetTempPath(), "galatea-empty-store-" + Guid.NewGuid().ToString "N")

    Directory.CreateDirectory dir |> ignore

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    connection.Close()

    Store.init dir

    Expect.equal (metadataValue dir "schema_version") "1" "an empty database is an interrupted initialization"

    let identity = metadataValue dir "store_id" :?> string
    let valid, parsed = Guid.TryParseExact(identity, "D")
    Expect.isTrue valid "recovered initialization has a canonical store identity"
    Expect.notEqual parsed Guid.Empty "recovered initialization has a non-empty store identity"

let ``store lock preserves acquisition failures without guessing their cause`` () =
    let dir = tmpDir ()

    use first =
        match Store.acquireLock dir with
        | Ok handle -> handle
        | Error error -> failtestf "first lock acquisition failed: %A" error

    match Store.acquireLock dir with
    | Error error ->
        Expect.isTrue (error :? IOException) "the original FileStream failure remains typed"
        Expect.stringContains error.Message (Path.Combine(dir, "lock")) "the failing lock path remains observable"
    | Ok handle ->
        handle.Dispose()
        failtest "exclusive acquisition must fail while the first handle remains open"

    let parent =
        Path.Combine(Path.GetTempPath(), "galatea-lock-test-" + Guid.NewGuid().ToString "N")

    Directory.CreateDirectory parent |> ignore
    let file = Path.Combine(parent, "not-a-directory")
    File.WriteAllText(file, "occupied")

    match Store.acquireLock (Path.Combine(file, "store")) with
    | Error error ->
        Expect.isTrue
            (error.Message.Contains(file, StringComparison.Ordinal))
            "the original failing path remains observable"
    | Ok handle ->
        handle.Dispose()
        failtest "a directory/IO failure cannot acquire a store lock"

let ``each store has a stable valid identity in authoritative metadata`` () =
    let first = tmpDir ()
    let second = tmpDir ()
    let firstIdentity = metadataValue first "store_id" :?> string
    let secondIdentity = metadataValue second "store_id" :?> string
    let valid, parsed = Guid.TryParseExact(firstIdentity, "D")

    Expect.isTrue valid "store_id is a canonical UUID"
    Expect.notEqual parsed Guid.Empty "store_id cannot be the empty UUID"
    Expect.notEqual firstIdentity secondIdentity "independent stores have independent identities"

    Store.init first
    Expect.equal (metadataValue first "store_id" :?> string) firstIdentity "reopening preserves store identity"

let ``schema validation rejects a missing or malformed store identity`` () =
    let missing = tmpDir ()
    executeSql missing "DELETE FROM metadata WHERE key='store_id';"
    Expect.throws (fun () -> Store.init missing) "store identity is required"

    let malformed = tmpDir ()
    executeSql malformed "UPDATE metadata SET value='' WHERE key='store_id';"
    Expect.throws (fun () -> Store.init malformed) "store identity must be a non-empty UUID"

let ``input commit is idempotent by principal and InputId`` () =
    let dir = tmpDir ()
    let event = input "same" "hello"
    let state1 = accepted State.initial (semanticInput event)

    Expect.equal (Store.commitInput dir 1000L event event.content state1) (InputCommitted(seq 1L)) "first input commits"

    Expect.equal
        (Store.commitInput dir 1001L event event.content state1)
        (InputDuplicate(seq 1L))
        "identical retry returns its sequence"

    let conflicting = input "same" "different"
    let conflictState = accepted State.initial (semanticInput conflicting)

    Expect.equal
        (Store.commitInput dir 1002L conflicting conflicting.content conflictState)
        InputConflict
        "conflicting reuse is refused"

    Expect.equal (semanticRecordsAfter dir (seq 0L) |> List.length) 1 "only one semantic event exists"

let ``input identity is bounded at the runtime boundary`` () =
    let invalid id =
        { inputId = InputId id
          principal = Principal "ada"
          content = [ Text "hello" ] }

    Expect.isError (AttributedInput.validate (invalid "")) "an empty input identity is not durable attribution"

    Expect.isError
        (AttributedInput.validate (invalid (String.replicate (InputId.maxUtf8Bytes + 1) "x")))
        "an unbounded input identity cannot become a database key"

let ``a clean model frontier admits attributed input before dispatch`` () =
    let dir = tmpDir ()
    let first = input "one" "first"
    let state1 = accepted State.initial (semanticInput first)
    Store.commitInput dir 1000L first first.content state1 |> ignore

    let second = input "two" "second"
    let state2 = accepted state1 (semanticInput second)

    Expect.equal
        (Store.commitInput dir 1001L second second.content state2)
        (InputCommitted(seq 2L))
        "pending attributed input may join a model frontier that no physical attempt owns"

let ``input identity is bound to the raw payload while semantic history stores the admitted view`` () =
    let dir = tmpDir ()
    let raw = input "large" (String.replicate 10000 "x")
    let admitted = input "large" "content preview; full content: blob abc"
    let state1 = accepted State.initial (semanticInput admitted)

    Expect.equal
        (Store.commitInput dir 1000L raw admitted.content state1)
        (InputCommitted(seq 1L))
        "the raw identity and admitted semantic view commit together"

    Expect.equal
        (Store.checkInput dir raw)
        (Some(ExistingDuplicate(seq 1L)))
        "the same raw retry is recognized before context-sensitive admission"

    Expect.equal
        (semanticRecordsAfter dir (seq 0L) |> List.map _.event)
        [ semanticInput admitted ]
        "semantic history contains only the admitted lossless view"

    let differentRaw = input "large" (String.replicate 9999 "x")

    Expect.equal
        (Store.checkInput dir differentRaw)
        (Some ExistingConflict)
        "reusing the identity for different raw content is refused"

let ``scheduled wake input identity is canonical at the append boundary`` () =
    let dir = tmpDir ()
    let canonical = WakeInput.create (Instant 10_000L)

    let forged =
        { canonical with
            inputId = InputId "someone-else:10_000" }

    let state = accepted State.initial (semanticInput forged)

    Expect.throws
        (fun () -> Store.commitInput dir 10_000L forged forged.content state |> ignore)
        "clock input cannot commit under an identity not derived from its absolute instant"

    Expect.isEmpty (semanticRecordsAfter dir (seq 0L)) "the invalid reserved input leaves no semantic fact"

let ``scheduled wake admission cannot change the canonical instant`` () =
    let dir = tmpDir ()
    let raw = WakeInput.create (Instant 10_000L)
    let admitted = WakeInput.create (Instant 20_000L)
    let state = accepted State.initial (Input(raw.principal, admitted.content))

    Expect.throws
        (fun () -> Store.commitInput dir 10_000L raw admitted.content state |> ignore)
        "the raw wake identity and committed semantic wake must name the same instant"

    Expect.isEmpty (semanticRecordsAfter dir (seq 0L)) "a divergent wake admission leaves no semantic fact"

let ``genesis is authoritative in SQLite`` () =
    let dir = rawStore ()

    let record =
        { roleIdentity = "default"
          projectIdentity = "/project"
          constitutionSource = "/role/constitution.md"
          constitution = "constitution"
          profileSource = Some "/role/profile.md"
          profile = Some "profile"
          createdAt = Instant 1000L }

    Store.createGenesis dir record
    Expect.equal (Store.readGenesis dir) (Some record) "the exact genesis record is authoritative"
    Expect.equal (Persistence.recover dir).state State.initial "genesis fixes the only valid initial semantic state"
    Store.createGenesis dir record

    let conflict =
        { record with
            projectIdentity = "/other" }

    Expect.throws (fun () -> Store.createGenesis dir conflict) "conflicting genesis is refused"

let ``semantic append requires authoritative genesis`` () =
    let dir = rawStore ()
    let value = input "one" "hello"
    let state = accepted State.initial (semanticInput value)

    Expect.throws
        (fun () -> Store.commitInput dir 1000L value value.content state |> ignore)
        "semantic history cannot exist without its immutable genesis"

let ``recovery requires authoritative genesis`` () =
    let dir = rawStore ()

    Expect.throws
        (fun () -> Persistence.recover dir |> ignore)
        "recovery cannot manufacture an identity for an unseeded store"

let ``model reply closes its attempt and binds artifact and delivery atomically`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let state1 = accepted State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content state1 |> ignore

    let attempt = modelAttempt "model-1" (seq 1L)

    Store.openModelAttempt dir attempt
    let parts = [ ReplyPart.Content(Text "hello") ]
    let reply = Reply parts
    let state2 = accepted state1 reply
    let providerArtifact = "provider-\u0000🧠-private"

    let sequence =
        Store.acceptModelReply dir attempt.id 1001L parts state2 (Some providerArtifact)

    Expect.equal sequence (seq 2L) "reply commits next"

    let stored = modelAttemptRecords dir |> List.exactlyOne
    Expect.equal stored.progress (ModelAttemptProgress.Accepted(seq 2L)) "attempt points to its accepted reply"

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT reply_seq FROM model_attempts WHERE id='model-1';"
    Expect.equal (command.ExecuteScalar() |> Convert.ToInt64) 2L "reply lineage is a relational fact, not JSON only"

    command.CommandText <- "SELECT artifact_utf8_bytes FROM provider_artifacts WHERE reply_seq=2;"

    Expect.equal
        (command.ExecuteScalar() |> Convert.ToInt64)
        (int64 (Utf8.byteCount providerArtifact))
        "artifact metadata records its strict UTF-8 representation"

    command.CommandText <- "SELECT typeof(artifact) FROM provider_artifacts WHERE reply_seq=2;"
    Expect.equal (command.ExecuteScalar() :?> string) "blob" "the durable payload is the measured UTF-8 byte sequence"

    Expect.equal
        (Store.tryReadProviderArtifact dir (seq 2L) |> Option.map _.artifact)
        (Some providerArtifact)
        "artifact is operational and keeps its exact strict UTF-8 text, including NUL"

    let artifactWindow =
        Store.readProviderArtifactWindow
            dir
            (seq 2L)
            (int64 (Utf8.byteCount providerArtifact))
            modelBinding
            modelBinding.authorityRevision
            catalog.revision

    Expect.equal
        (artifactWindow.availableNewestFirst |> List.map _.artifact)
        [ providerArtifact ]
        "bounded window materialization slices UTF-8 bytes rather than SQLite TEXT"

    let artifactPage =
        Store.scanProviderArtifactsBefore dir None 1 (int64 Int32.MaxValue)

    Expect.sequenceEqual (artifactPage.records |> List.map _.replySeq) [ seq 2L ] "artifact pages are newest-first"
    Expect.equal (artifactPage.records |> List.map _.artifact) [ providerArtifact ] "artifact pages preserve NUL text"

    Expect.isEmpty
        (Store.scanProviderArtifactsBefore dir (Some(seq 2L)) 1 (int64 Int32.MaxValue)).records
        "the artifact page cursor is exclusive"

    Expect.equal (Store.pendingDeliveries dir |> List.map _.sequence) [ seq 2L ] "delivery is owed after commit"

let ``provider artifact cannot exceed its recorded admission capacity`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let state1 = accepted State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content state1 |> ignore

    let attempt =
        { modelAttempt "model-1" state1.head with
            admissionCapacityUnits = 5 }

    Store.openModelAttempt dir attempt
    let parts = [ ReplyPart.Content(Text "ok") ]
    let state2 = accepted state1 (Reply parts)

    Expect.throws
        (fun () -> Store.acceptModelReply dir attempt.id 1001L parts state2 (Some "界界") |> ignore)
        "Store applies the UTF-8 artifact-size fence even for a direct model client"

    Expect.equal
        (Store.scanSemanticBefore dir None 2 (int64 Int32.MaxValue)
         |> _.records
         |> List.map (_.record.sequence))
        [ seq 1L ]
        "the oversized reply rolls back"

    Expect.equal
        (modelAttemptRecords dir |> List.exactlyOne |> _.progress)
        ModelAttemptProgress.Open
        "the attempt remains due"

    Expect.isNone (Store.tryReadProviderArtifact dir (seq 2L)) "no oversized artifact is persisted"

let ``provider artifact recall scan bounds bytes before materializing payloads`` () =
    let dir = tmpDir ()
    let mutable state = State.initial
    let replies = ResizeArray<SemanticSeq>()

    for index in 1..3 do
        let inputEvent = input (sprintf "input-%d" index) "go"
        let inputState = accepted state (semanticInput inputEvent)

        Store.commitInput dir (int64 (index * 2)) inputEvent inputEvent.content inputState
        |> ignore

        let attempt =
            { modelAttempt (sprintf "model-%d" index) inputState.head with
                admissionCapacityUnits = 1024 }

        Store.openModelAttempt dir attempt
        let parts = [ ReplyPart.Content(Text "ok") ]
        let replyState = accepted inputState (Reply parts)
        let artifact = String(char (int 'a' + index), 128)

        let reply =
            Store.acceptModelReply dir attempt.id (int64 (index * 2 + 1)) parts replyState (Some artifact)

        replies.Insert(0, reply)
        state <- replyState

    let first = Store.scanProviderArtifactsBefore dir None 1 (int64 Int32.MaxValue)

    let second =
        Store.scanProviderArtifactsBefore dir (Some first.records.Head.replySeq) 1 (int64 Int32.MaxValue)

    let byteBudget = first.materializedUtf8Bytes + second.materializedUtf8Bytes

    let indivisible = Store.scanProviderArtifactsBefore dir None 64 1L

    Expect.sequenceEqual
        (indivisible.records |> List.map _.replySeq)
        [ replies[0] ]
        "one complete artifact is the indivisible progress unit"

    Expect.isGreaterThan indivisible.materializedUtf8Bytes 1L "the first record may exceed the aggregate scan target"

    Expect.equal
        indivisible.nextBefore
        (Some replies[0])
        "older artifacts remain reachable after the indivisible record"

    let third = replies[2]
    let (SemanticSeq thirdValue) = third

    executeSql dir (sprintf "UPDATE provider_artifacts SET artifact=X'FF' WHERE reply_seq=%d;" thirdValue)

    let bounded = Store.scanProviderArtifactsBefore dir None 64 byteBudget

    Expect.sequenceEqual
        (bounded.records |> List.map _.replySeq)
        [ replies[0]; replies[1] ]
        "the scan materializes only the newest prefix inside its cumulative UTF-8 byte budget"

    Expect.isLessThanOrEqual
        bounded.materializedUtf8Bytes
        byteBudget
        "a multi-record scan stays inside its cumulative byte budget"

    Expect.equal
        bounded.nextBefore
        (Some replies[1])
        "the exclusive continuation resumes below the last materialized payload"

let ``provider artifact continuation scan is bounded newest-first`` () =
    let dir = tmpDir ()
    let artifactSize = 512
    let artifact = String('x', artifactSize)

    let _, newestFirst =
        ((State.initial, []), [ 1..32 ])
        ||> List.fold (fun (state, replies) index ->
            let inputEvent = input (sprintf "input-%d" index) "go"
            let inputState = accepted state (semanticInput inputEvent)

            Store.commitInput dir (int64 (index * 2)) inputEvent inputEvent.content inputState
            |> ignore

            let attempt =
                { modelAttempt (sprintf "model-%d" index) inputState.head with
                    admissionCapacityUnits = artifactSize }

            Store.openModelAttempt dir attempt
            let parts = [ ReplyPart.Content(Text "ok") ]
            let replyState = accepted inputState (Reply parts)

            let reply =
                Store.acceptModelReply dir attempt.id (int64 (index * 2 + 1)) parts replyState (Some artifact)

            replyState, reply :: replies)

    let newest = List.head newestFirst
    let boundary = List.item 1 newestFirst
    let (SemanticSeq boundaryValue) = boundary

    // The immediately adjacent over-budget payload must remain unread; its metadata alone establishes the cutoff.
    executeSql
        dir
        (sprintf "UPDATE provider_artifacts SET artifact='corrupt-boundary' WHERE reply_seq=%d;" boundaryValue)

    let bounded =
        Store.readProviderArtifactWindow
            dir
            (seq 1L)
            (int64 artifactSize)
            modelBinding
            modelBinding.authorityRevision
            catalog.revision

    Expect.sequenceEqual
        (bounded.availableNewestFirst |> List.map _.replySeq)
        [ newest ]
        "only artifacts inside the aggregate budget are materialized"

    Expect.equal
        bounded.cutoff
        (Some(boundary, int64 artifactSize))
        "the first unmaterialized artifact remains an explicit semantic cutoff"

    // Restore the boundary, then make the newest lineage incompatible and its payload invalid. Metadata filtering must
    // skip it without reading the payload or consuming the compatible-artifact budget.
    let (SemanticSeq newestValue) = newest
    let third = List.item 2 newestFirst

    executeSql dir (sprintf "UPDATE provider_artifacts SET artifact='%s' WHERE reply_seq=%d;" artifact boundaryValue)

    executeSql
        dir
        (sprintf "UPDATE provider_artifacts SET artifact='corrupt-incompatible' WHERE reply_seq=%d;" newestValue)

    executeSql
        dir
        (sprintf
            "UPDATE model_attempts SET attempt_json=json_set(attempt_json, '$.provider', 'other-provider') WHERE reply_seq=%d;"
            newestValue)

    let afterFilter =
        Store.readProviderArtifactWindow
            dir
            (seq 1L)
            (int64 artifactSize)
            modelBinding
            modelBinding.authorityRevision
            catalog.revision

    Expect.sequenceEqual
        (afterFilter.availableNewestFirst |> List.map _.replySeq)
        [ boundary ]
        "incompatible artifact metadata does not consume budget or materialize its payload"

    Expect.equal afterFilter.cutoff (Some(third, int64 artifactSize)) "the next compatible artifact is the cutoff"

let ``model attempt opens only for the current due head`` () =
    let attempt basedOn =
        modelAttempt (Guid.NewGuid().ToString "N") basedOn

    let resting = tmpDir ()

    Expect.throws
        (fun () -> Store.openModelAttempt resting (attempt (seq 0L)))
        "a resting state cannot acquire a model attempt"

    let due = tmpDir ()
    let event = input "one" "hello"
    let state1 = accepted State.initial (semanticInput event)
    Store.commitInput due 1000L event event.content state1 |> ignore

    Expect.throws
        (fun () -> Store.openModelAttempt due (attempt (seq 0L)))
        "an attempt cannot claim a stale semantic head"

    Store.openModelAttempt due (attempt (seq 1L))

    Expect.throws
        (fun () -> Store.openModelAttempt due (attempt (seq 1L)))
        "one semantic step cannot have two simultaneous model attempts"

let ``an open model attempt owns semantic input admission`` () =
    let dir = tmpDir ()
    let first = input "one" "first"
    let state1 = accepted State.initial (semanticInput first)
    Store.commitInput dir 1000L first first.content state1 |> ignore

    let opened = modelAttempt "model-exact-head" (seq 1L)

    Store.openModelAttempt dir opened

    let second = input "two" "second"
    let state2 = accepted state1 (semanticInput second)

    Expect.throws
        (fun () -> Store.commitInput dir 1001L second second.content state2 |> ignore)
        "input cannot enter semantic history while a model attempt owns the current head"

    Expect.equal
        (semanticRecordsAfter dir (seq 0L) |> List.map _.event)
        [ semanticInput first ]
        "the rejected input remains outside semantic history"

    Store.failModelAttempt dir opened.id "provider unavailable"

    Expect.equal
        (Store.commitInput dir 1002L second second.content state2)
        (InputCommitted(seq 2L))
        "input after a durable model pause is an explicit continuation"

let ``one due frontier admits only one physical model attempt`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let state1 = accepted State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content state1 |> ignore
    Store.openModelAttempt dir (modelAttempt "first-attempt" state1.head)
    Store.failModelAttempt dir "first-attempt" "provider unavailable"

    Expect.throws
        (fun () -> Store.openModelAttempt dir (modelAttempt "hidden-retry" state1.head))
        "a terminal attempt cannot be followed by an unfenced retry at the same semantic frontier"

    Expect.equal
        (modelAttemptRecords dir |> List.map _.id)
        [ "first-attempt" ]
        "the rejected retry leaves the attempt ledger unchanged"

let ``relational model progress cannot hide an open attempt with an incomplete transition`` () =
    let dir = tmpDir ()
    let first = input "one" "first"
    let state1 = accepted State.initial (semanticInput first)
    Store.commitInput dir 1000L first first.content state1 |> ignore
    Store.openModelAttempt dir (modelAttempt "model-1" state1.head)

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "UPDATE model_attempts SET status='Failed' WHERE id='model-1';"

    Expect.throws
        (fun () -> command.ExecuteNonQuery() |> ignore)
        "failed progress requires its error evidence in the same relational row"

    let second = input "two" "second"
    let state2 = accepted state1 (semanticInput second)

    Expect.throws
        (fun () -> Store.commitInput dir 1001L second second.content state2 |> ignore)
        "the rejected relational transition leaves the physical dispatch open"

    Expect.equal
        (semanticRecordsAfter dir (seq 0L) |> List.length)
        1
        "the rejected input leaves semantic history unchanged"

let ``reply acceptance rejects contracts absent from the recorded catalog`` () =
    let attempt id = modelAttempt id (seq 1L)

    let reject id part =
        let dir = tmpDir ()
        let inputEvent = input "one" "hello"
        let state1 = accepted State.initial (semanticInput inputEvent)
        Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore
        let opened = attempt id
        Store.openModelAttempt dir opened
        let parts = [ part ]
        let reply = Reply parts
        let state2 = accepted state1 reply
        Expect.throws (fun () -> Store.acceptModelReply dir id 1001L parts state2 None |> ignore) "reply is refused"
        Expect.equal (semanticRecordsAfter dir (seq 0L) |> List.length) 1 "no invalid reply was appended"

        Expect.equal
            (modelAttemptRecords dir |> List.exactlyOne |> _.progress)
            ModelAttemptProgress.Open
            "attempt stays open"

    let absent = ToolDefinition.create (ToolName "absent") "not offered" None
    reject "absent-contract" (ReplyPart.ToolCall(absent.contract, ToolArgs "{}"))

let ``effect completion closes the open attempt with ToolResolved atomically`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    let definition = contract "first"

    let openedModelAttempt = modelAttempt "model-1" (seq 1L)

    Store.openModelAttempt dir openedModelAttempt

    let callId = ToolCallId(seq 2L, 0)

    let parts = [ ReplyPart.ToolCall(definition.contract, ToolArgs "{}") ]
    let reply = Reply parts

    let state2 = accepted state1 reply

    Store.acceptModelReply dir openedModelAttempt.id 1001L parts state2 None
    |> ignore

    let attempt = effectAttempt callId definition (ToolArgs "{}")

    Expect.equal (Store.openEffectAttempt dir attempt) EffectAttemptOpened "attempt opens once"
    Expect.equal (Store.openEffectAttempt dir attempt) (EffectAttemptExists attempt) "an open attempt is never reopened"

    let outcome = ToolOutcome.returned [ Text "done" ]
    let resolution = ToolResolved(callId, outcome)
    let state3 = accepted state2 resolution

    Expect.equal
        (Store.completeEffect dir 1002L callId (ProvenStopped outcome) state3)
        (seq 3L)
        "resolution commits next"

    let terminal = Store.tryReadEffectAttempt dir callId |> Option.get

    Expect.equal
        terminal.progress
        (EffectAttemptProgress.Closed(seq 3L, outcome))
        "the semantic outcome and stop proof form one legal terminal state"

let ``effect opening refuses a changed implementation binding before dispatch`` () =
    let dir = tmpDir ()
    let definition = contract "first"

    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    let openedModelAttempt = modelAttempt "model-1" (seq 1L)

    Store.openModelAttempt dir openedModelAttempt
    let callId = ToolCallId(seq 2L, 0)

    let parts = [ ReplyPart.ToolCall(definition.contract, ToolArgs "{}") ]
    let reply = Reply parts

    let state2 = accepted state1 reply

    Store.acceptModelReply dir openedModelAttempt.id 1001L parts state2 None
    |> ignore

    let attempt =
        { effectAttempt callId definition (ToolArgs "{}") with
            implementationDigest = Digest "new-implementation" }

    Expect.equal
        (Store.openEffectAttempt dir attempt)
        (EffectBindingChanged(Digest "implementation:first", Digest "new-implementation"))
        "a changed implementation is refused before an effect attempt opens"

let ``effect attempt must match the authoritative pending call`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    let openedModelAttempt = modelAttempt "model-1" (seq 1L)

    Store.openModelAttempt dir openedModelAttempt
    let definition = contract "first"
    let callId = ToolCallId(seq 2L, 0)

    let parts =
        [ ReplyPart.ToolCall(definition.contract, ToolArgs "{\"expected\":true}") ]

    let reply = Reply parts

    let state2 = accepted state1 reply

    Store.acceptModelReply dir openedModelAttempt.id 1001L parts state2 None
    |> ignore

    let mismatched =
        { effectAttempt callId definition (ToolArgs "{\"expected\":false}") with
            implementationDigest = Digest "impl" }

    Expect.throws
        (fun () -> Store.openEffectAttempt dir mismatched |> ignore)
        "different arguments cannot become the attempt authority for the pending call"

let ``delivery remains pending until its sequence is acknowledged`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let state1 = accepted State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content state1 |> ignore

    let attempt = modelAttempt "model-1" (seq 1L)

    Store.openModelAttempt dir attempt
    let parts = [ ReplyPart.Content(Text "hello") ]
    let reply = Reply parts
    let state2 = accepted state1 reply
    let replySeq = Store.acceptModelReply dir attempt.id 1001L parts state2 None
    Store.markDelivered dir replySeq
    Expect.isEmpty (Store.pendingDeliveries dir) "acknowledged output is not redelivered"

    Expect.throws
        (fun () -> Store.markDelivered dir replySeq)
        "acknowledging anything except one pending delivery is an explicit error"

let ``semantic reads fail stop on a sequence gap`` () =
    let dir = tmpDir ()
    let first = input "one" "first"
    let state1 = accepted State.initial (semanticInput first)
    Store.commitInput dir 1000L first first.content state1 |> ignore
    let paused = modelAttempt "paused-before-continuation" state1.head
    Store.openModelAttempt dir paused
    Store.failModelAttempt dir paused.id "provider unavailable"
    let second = input "two" "second"
    let state2 = accepted state1 (semanticInput second)
    Store.commitInput dir 1001L second second.content state2 |> ignore

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "DELETE FROM inputs WHERE seq=1; DELETE FROM semantic_events WHERE seq=1;"
    command.ExecuteNonQuery() |> ignore

    Expect.throws
        (fun () -> semanticRecordsAfter dir (seq 0L) |> ignore)
        "a gap cannot be presented as a continuous agent history"

let ``recovery repairs a logically corrupt snapshot from semantic history`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let correct = accepted State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content correct |> ignore

    let corrupt = { correct with phase = Rest }

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "UPDATE snapshots SET phase_json=@phase WHERE id=1;"

    command.Parameters.AddWithValue("@phase", Json.serialize corrupt.phase)
    |> ignore

    command.ExecuteNonQuery() |> ignore

    let recovered = Persistence.recover dir
    Expect.equal recovered.state.head (seq 1L) "recovery reaches the semantic head"
    Expect.equal recovered.state correct "semantic history, not the snapshot projection, defines state"

    Expect.equal (Store.readSnapshot dir) (Some correct) "the projection is repaired"

let ``recovery repairs are fenced by store identity and semantic head`` () =
    let source = tmpDir ()
    let target = tmpDir ()
    let sourceIdentity = Guid.Parse(metadataValue source "store_id" :?> string)

    Expect.throws
        (fun () -> Store.applyRecoveryRepairs target sourceIdentity State.initial None true)
        "validated facts from one store cannot mutate another store"

    let event = input "one" "hello"
    let current = accepted State.initial (semanticInput event)
    Store.commitInput target 1000L event event.content current |> ignore
    let targetIdentity = Guid.Parse(metadataValue target "store_id" :?> string)

    Expect.throws
        (fun () -> Store.applyRecoveryRepairs target targetIdentity State.initial None true)
        "a stale recovery frontier cannot overwrite a newer snapshot"

    Expect.equal
        (Store.readSnapshot target)
        (Some current)
        "a rejected recovery mutation leaves the authoritative frontier projection unchanged"

let ``recovery validates pending delivery before repairing its snapshot`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let correct = accepted State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content correct |> ignore
    let corrupt = { correct with phase = Rest }

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()

    command.CommandText <-
        "UPDATE snapshots SET phase_json=@phase WHERE id=1; INSERT INTO deliveries(seq, status) VALUES (1, 'Pending');"

    command.Parameters.AddWithValue("@phase", Json.serialize corrupt.phase)
    |> ignore

    command.ExecuteNonQuery() |> ignore

    Expect.throws
        (fun () -> Persistence.recover dir |> ignore)
        "an operational record that cannot be derived from semantic history fails recovery"

    Expect.equal
        (Store.readSnapshot dir)
        (Some corrupt)
        "recovery performs no repair before every operational record is validated"

let ``recovery requires every semantic Reply to have one accepted model attempt`` () =
    let dir, _ = acceptCallFreeReply ()
    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "DELETE FROM model_attempts WHERE id='model-1';"
    command.ExecuteNonQuery() |> ignore

    Expect.throws
        (fun () -> Persistence.recover dir |> ignore)
        "a call-free reply with no delivery or effect still requires accepted model lineage"

let ``recovery rejects accepted model lineage anchored to the wrong frontier`` () =
    let dir, _ = acceptCallFreeReply ()

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "UPDATE model_attempts SET based_on=0 WHERE id='model-1';"
    command.ExecuteNonQuery() |> ignore

    Expect.throws
        (fun () -> Persistence.recover dir |> ignore)
        "an accepted row cannot attach a reply to a semantic frontier that was not due"

let ``recovery rejects a terminal or open attempt bypassed by a non-Input event`` () =
    for status, error in [ "Open", None; "Failed", Some "provider failed" ] do
        let dir, _ = acceptCallFreeReply ()

        use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
        connection.Open()
        use command = connection.CreateCommand()

        command.CommandText <-
            "UPDATE model_attempts SET status=@status, error=@error, reply_seq=NULL WHERE id='model-1';"

        command.Parameters.AddWithValue("@status", status) |> ignore

        command.Parameters.AddWithValue("@error", error |> Option.map box |> Option.defaultValue DBNull.Value)
        |> ignore

        command.ExecuteNonQuery() |> ignore

        Expect.throws
            (fun () -> Persistence.recover dir |> ignore)
            "an unaccepted attempt cannot be bypassed by a semantic Reply"

let ``a quiescence barrier prevents a later model attempt`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore
    Store.openModelAttempt dir (modelAttempt "model-1" state1.head)
    let definition = contract "first"
    let callId = ToolCallId(seq 2L, 0)
    let args = ToolArgs "{}"
    let parts = [ ReplyPart.ToolCall(definition.contract, args) ]
    let state2 = accepted state1 (Reply parts)
    Store.acceptModelReply dir "model-1" 1001L parts state2 None |> ignore

    let effect = effectAttempt callId definition args

    Store.openEffectAttempt dir effect |> ignore
    let outcome, observation = returnedMayStillRun [ Text "done" ]
    let state3 = accepted state2 (ToolResolved(callId, outcome))
    Store.completeEffect dir 1002L callId observation state3 |> ignore

    Expect.throws
        (fun () -> Store.openModelAttempt dir (modelAttempt "model-2" state3.head))
        "provider IO cannot overtake a possibly live tool effect"

let ``a quiescence barrier prevents a later tool effect attempt`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore
    Store.openModelAttempt dir (modelAttempt "model-1" state1.head)
    let first = contract "first"
    let second = contract "second"
    let args = ToolArgs "{}"

    let parts =
        [ ReplyPart.ToolCall(first.contract, args)
          ReplyPart.ToolCall(second.contract, args) ]

    let state2 = accepted state1 (Reply parts)
    Store.acceptModelReply dir "model-1" 1001L parts state2 None |> ignore
    let firstId = ToolCallId(seq 2L, 0)

    let effect callId (definition: ToolDefinition) : EffectAttempt = effectAttempt callId definition args

    Store.openEffectAttempt dir (effect firstId first) |> ignore
    let outcome, observation = returnedMayStillRun [ Text "done" ]
    let state3 = accepted state2 (ToolResolved(firstId, outcome))
    Store.completeEffect dir 1002L firstId observation state3 |> ignore

    Expect.throws
        (fun () -> Store.openEffectAttempt dir (effect (ToolCallId(seq 2L, 1)) second) |> ignore)
        "a later serial call cannot overtake a possibly live earlier effect"

let ``a quiescence barrier prevents later input admission`` () =
    let dir = tmpDir ()
    let first = contract "first"
    let state2, args = acceptToolReply dir [ first ]
    let firstId = ToolCallId(seq 2L, 0)
    Store.openEffectAttempt dir (effectAttempt firstId first args) |> ignore
    let outcome, observation = returnedMayStillRun [ Text "done" ]
    let state3 = accepted state2 (ToolResolved(firstId, outcome))
    Store.completeEffect dir 1002L firstId observation state3 |> ignore
    let later = input "two" "continue"
    let state4 = accepted state3 (semanticInput later)

    Expect.throws
        (fun () -> Store.commitInput dir 1003L later later.content state4 |> ignore)
        "input admission cannot overtake a possibly live effect"

    Expect.equal
        (semanticRecordsAfter dir (seq 0L) |> List.length)
        3
        "the rejected input leaves semantic history unchanged"

let ``a quiescence barrier prevents a later no-effect tool outcome`` () =
    let dir = tmpDir ()
    let first = contract "first"
    let second = contract "second"
    let state2, args = acceptToolReply dir [ first; second ]
    let firstId = ToolCallId(seq 2L, 0)
    let secondId = ToolCallId(seq 2L, 1)
    Store.openEffectAttempt dir (effectAttempt firstId first args) |> ignore
    let firstOutcome, observation = returnedMayStillRun [ Text "first done" ]
    let state3 = accepted state2 (ToolResolved(firstId, firstOutcome))
    Store.completeEffect dir 1002L firstId observation state3 |> ignore
    let secondOutcome = ToolOutcome.returned [ Text "second done" ]
    let state4 = accepted state3 (ToolResolved(secondId, secondOutcome))

    Expect.throws
        (fun () ->
            Store.commitToolOutcomeWithoutEffect dir 1003L (ToolResolved(secondId, secondOutcome)) state4
            |> ignore)
        "an immediate or pre-open result cannot overtake a possibly live effect"

    Expect.equal
        (semanticRecordsAfter dir (seq 0L) |> List.length)
        3
        "the rejected result leaves semantic history unchanged"

let ``recovery rejects a stale quiescence barrier overtaken by semantic work`` () =
    let dir = tmpDir ()
    let first = contract "first"
    let second = contract "second"
    let state2, args = acceptToolReply dir [ first; second ]
    let firstId = ToolCallId(seq 2L, 0)
    let secondId = ToolCallId(seq 2L, 1)
    let firstAttempt = effectAttempt firstId first args
    Store.openEffectAttempt dir firstAttempt |> ignore
    let firstOutcome = ToolOutcome.returned [ Text "first done" ]
    let state3 = accepted state2 (ToolResolved(firstId, firstOutcome))

    Store.completeEffect dir 1002L firstId (ProvenStopped firstOutcome) state3
    |> ignore

    let secondOutcome = ToolOutcome.returned [ Text "second done" ]
    let state4 = accepted state3 (ToolResolved(secondId, secondOutcome))

    Store.commitToolOutcomeWithoutEffect dir 1003L (ToolResolved(secondId, secondOutcome)) state4
    |> ignore

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "UPDATE effect_attempts SET status='Barrier' WHERE reply_seq=2 AND call_index=0;"

    command.ExecuteNonQuery() |> ignore

    Expect.throws
        (fun () -> Persistence.recover dir |> ignore)
        "recovery must reject a barrier whose effect was already overtaken"

let ``blocking effect reads prove the complete originating call lineage`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore
    Store.openModelAttempt dir (modelAttempt "model-1" state1.head)
    let definition = contract "first"
    let callId = ToolCallId(seq 2L, 0)
    let args = ToolArgs "{}"
    let parts = [ ReplyPart.ToolCall(definition.contract, args) ]
    let state2 = accepted state1 (Reply parts)
    Store.acceptModelReply dir "model-1" 1001L parts state2 None |> ignore

    let effect = effectAttempt callId definition args

    Store.openEffectAttempt dir effect |> ignore

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT attempt_json FROM effect_attempts WHERE reply_seq=2 AND call_index=0;"
    let persisted = command.ExecuteScalar() :?> string
    command.CommandText <- "UPDATE effect_attempts SET attempt_json=@attempt WHERE reply_seq=2 AND call_index=0;"

    command.Parameters.AddWithValue(
        "@attempt",
        replaceJsonProperty persisted "args" (Json.serialize (ToolArgs "{\"tampered\":true}"))
    )
    |> ignore

    command.ExecuteNonQuery() |> ignore

    Expect.throws
        (fun () -> Store.readBlockingEffectAttempts dir |> ignore)
        "reconciliation never receives an attempt whose args drifted from its accepted reply"

let ``model attempt JSON contains only immutable dispatch lineage`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore
    let attempt = modelAttempt "model-row" state1.head
    Store.openModelAttempt dir attempt

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT attempt_json FROM model_attempts WHERE id='model-row';"
    let json = command.ExecuteScalar() :?> string

    Expect.isFalse (json.Contains("model-row", StringComparison.Ordinal)) "the relational row key is not duplicated"
    Expect.isFalse (json.Contains("progress", StringComparison.OrdinalIgnoreCase)) "mutable progress is not duplicated"

    Expect.stringContains
        json
        "admissionCapacityUnits"
        "the persisted lineage names the hard response-admission capacity"

    Expect.isFalse
        (json.Contains("\"budget", StringComparison.OrdinalIgnoreCase))
        "the dispatch lineage does not misname admission capacity as an assembly budget"

    Expect.isFalse
        (json.Contains("\"binding\"", StringComparison.Ordinal))
        "storage remains independent of runtime grouping"

    Expect.isFalse
        (json.Contains("\"toolActivation\"", StringComparison.Ordinal))
        "storage remains independent of runtime grouping"

let ``effect attempt JSON contains only immutable dispatch lineage`` () =
    let dir = tmpDir ()
    let first = contract "first"
    let _, args = acceptToolReply dir [ first; first ]
    let firstId = ToolCallId(seq 2L, 0)
    let attempt = effectAttempt firstId first args
    Store.openEffectAttempt dir attempt |> ignore

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT attempt_json FROM effect_attempts WHERE reply_seq=2 AND call_index=0;"

    let json = command.ExecuteScalar() :?> string

    Expect.isFalse
        (json.Contains("callId", StringComparison.OrdinalIgnoreCase))
        "semantic coordinates are not duplicated"

    Expect.isFalse (json.Contains("progress", StringComparison.OrdinalIgnoreCase)) "mutable progress is not duplicated"
    Expect.isFalse (json.Contains("\"call\"", StringComparison.Ordinal)) "storage keeps semantic coordinates relational"
    Expect.isFalse (json.Contains("\"activation\"", StringComparison.Ordinal)) "storage keeps flat immutable lineage"

let ``recovery rejects a failed model attempt with invalid authority lineage`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    let failed = modelAttempt "failed" state1.head
    Store.openModelAttempt dir failed
    Store.failModelAttempt dir failed.id "provider failed"

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()

    command.CommandText <- "SELECT attempt_json FROM model_attempts WHERE id=@id;"
    command.Parameters.AddWithValue("@id", failed.id) |> ignore
    let persisted = command.ExecuteScalar() :?> string
    command.Parameters.Clear()

    command.CommandText <- "UPDATE model_attempts SET attempt_json=@attempt WHERE id=@id;"

    command.Parameters.AddWithValue(
        "@attempt",
        replaceJsonProperty persisted "authorityRevision" (Json.serialize (AuthorityRevision "missing"))
    )
    |> ignore

    command.Parameters.AddWithValue("@id", failed.id) |> ignore
    command.ExecuteNonQuery() |> ignore

    let recoveryError =
        try
            Persistence.recover dir |> ignore
            None
        with error ->
            Some error

    match recoveryError with
    | Some error ->
        Expect.equal
            error.Message
            "unknown authority_revisions revision missing"
            "batched validation preserves the exact failed lineage reason"
    | None -> failtest "an unproved failed attempt cannot manufacture a pause at the current due head"

let ``batched recovery validation preserves catalog and binding lineage failures`` () =
    for lineage, field, value, expectedError in
        [ "catalog",
          "catalogRevision",
          Json.serialize (CatalogRevision "missing"),
          "unknown catalog_revisions revision missing"
          "binding", "bindingSetDigest", Json.serialize (Digest "missing"), "unknown or inconsistent tool binding set" ] do
        let dir = tmpDir ()
        let inputEvent = input "one" "go"
        let state1 = accepted State.initial (semanticInput inputEvent)
        Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

        let failed = modelAttempt "failed" state1.head
        Store.openModelAttempt dir failed
        Store.failModelAttempt dir failed.id "provider failed"

        use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
        connection.Open()
        use command = connection.CreateCommand()

        command.CommandText <- "SELECT attempt_json FROM model_attempts WHERE id=@id;"
        command.Parameters.AddWithValue("@id", failed.id) |> ignore
        let persisted = command.ExecuteScalar() :?> string
        command.Parameters.Clear()

        command.CommandText <- "UPDATE model_attempts SET attempt_json=@attempt WHERE id=@id;"

        command.Parameters.AddWithValue("@attempt", replaceJsonProperty persisted field value)
        |> ignore

        command.Parameters.AddWithValue("@id", failed.id) |> ignore
        command.ExecuteNonQuery() |> ignore

        let recoveryError =
            try
                Persistence.recover dir |> ignore
                None
            with error ->
                Some error

        match recoveryError with
        | Some error -> Expect.equal error.Message expectedError (lineage + " lineage failure remains exact")
        | None -> failtestf "recovery accepted a model attempt with missing %s lineage" lineage

let ``recovery rejects multiple failed or interrupted attempts for one logical model step`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()

    Expect.throws
        (fun () ->
            command.CommandText <-
                "INSERT INTO model_attempts(id, based_on, status, error, attempt_json) VALUES ('failed', 1, 'Failed', 'provider failed', '{}'); INSERT INTO model_attempts(id, based_on, status, error, attempt_json) VALUES ('interrupted', 1, 'Interrupted', 'process interrupted', '{}');"

            command.ExecuteNonQuery() |> ignore)
        "the no-retry frontier is protected by a relational uniqueness constraint"

let ``recovery rejects a persisted Refused outcome with MayStillRun`` () =
    let dir = tmpDir ()
    let first = contract "first"
    let state2, args = acceptToolReply dir [ first ]
    let firstId = ToolCallId(seq 2L, 0)
    let attempt = effectAttempt firstId first args
    Store.openEffectAttempt dir attempt |> ignore
    let refusal = ToolOutcome.refused "not_started" "the target did not start"
    let state3 = accepted state2 (ToolResolved(firstId, refusal))
    Store.completeEffect dir 1002L firstId (ProvenStopped refusal) state3 |> ignore

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "UPDATE effect_attempts SET status='Barrier' WHERE reply_seq=2 AND call_index=0;"

    command.ExecuteNonQuery() |> ignore

    Expect.throws
        (fun () -> Persistence.recover dir |> ignore)
        "persistence must reject refusal without proof that the invocation stopped"

let ``relational model progress rejects acceptance without reply lineage`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let state1 = accepted State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content state1 |> ignore

    let attempt = modelAttempt "model-1" (seq 1L)

    Store.openModelAttempt dir attempt
    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "UPDATE model_attempts SET status='Accepted' WHERE id='model-1';"

    Expect.throws
        (fun () -> command.ExecuteNonQuery() |> ignore)
        "accepted progress and its reply sequence must change atomically"

    Expect.equal
        (modelAttemptRecords dir |> List.exactlyOne).progress
        ModelAttemptProgress.Open
        "the rejected transition changes nothing"

let ``recovery streams across multiple semantic and model-attempt pages`` () =
    let dir = tmpDir ()
    let mutable state = State.initial

    for index in 1..257 do
        let inputEvent = input (sprintf "page-%d" index) "continue"
        let afterInput = accepted state (semanticInput inputEvent)

        Store.commitInput dir (int64 index * 2L) inputEvent inputEvent.content afterInput
        |> ignore

        let attempt = modelAttempt (sprintf "model-%d" index) afterInput.head
        Store.openModelAttempt dir attempt
        let afterReply = accepted afterInput (Reply [])

        Store.acceptModelReply dir attempt.id (int64 index * 2L + 1L) [] afterReply None
        |> ignore

        state <- afterReply

    let recovered = Persistence.recover dir
    Expect.equal recovered.state state "the merge cursor crosses both 256-row boundaries without losing lineage"

    Expect.equal
        (Store.foldSemantic dir (fun count _ -> count + 1) 0)
        514
        "the streaming fold visits the complete gapless history"

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "DELETE FROM inputs WHERE seq=257; DELETE FROM semantic_events WHERE seq=257;"
    command.ExecuteNonQuery() |> ignore

    Expect.throws
        (fun () -> Persistence.recover dir |> ignore)
        "incremental recovery detects a gap after crossing its first page"

let tests =
    testList
        "Galatea.Runtime.StoreTests"
        [ testList
              "unit"
              [ testCase
                    "the only development schema separates semantic and operational records"
                    ``the only development schema separates semantic and operational records``
                testCase
                    "schema validation requires the complete current index shape"
                    ``schema validation requires the complete current index shape``
                testCase
                    "semantic history scans descend by exclusive sequence and retain tool attribution"
                    ``semantic history scans descend by exclusive sequence and retain tool attribution``
                testCase
                    "semantic history recall scan bounds bytes before materializing events"
                    ``semantic history recall scan bounds bytes before materializing events``
                testCase
                    "reading an uninitialized directory does not create a store"
                    ``reading an uninitialized directory does not create a store``
                testCase
                    "initialization completes an existing empty database"
                    ``initialization completes an existing empty database``
                testCase
                    "store lock preserves acquisition failures without guessing their cause"
                    ``store lock preserves acquisition failures without guessing their cause``
                testCase
                    "each store has a stable valid identity in authoritative metadata"
                    ``each store has a stable valid identity in authoritative metadata``
                testCase
                    "schema validation rejects a missing or malformed store identity"
                    ``schema validation rejects a missing or malformed store identity``
                testCase
                    "input commit is idempotent by principal and InputId"
                    ``input commit is idempotent by principal and InputId``
                testCase
                    "input identity is bounded at the runtime boundary"
                    ``input identity is bounded at the runtime boundary``
                testCase
                    "a clean model frontier admits attributed input before dispatch"
                    ``a clean model frontier admits attributed input before dispatch``
                testCase
                    "input identity is bound to the raw payload while semantic history stores the admitted view"
                    ``input identity is bound to the raw payload while semantic history stores the admitted view``
                testCase
                    "scheduled wake input identity is canonical at the append boundary"
                    ``scheduled wake input identity is canonical at the append boundary``
                testCase
                    "scheduled wake admission cannot change the canonical instant"
                    ``scheduled wake admission cannot change the canonical instant``
                testCase "genesis is authoritative in SQLite" ``genesis is authoritative in SQLite``
                testCase
                    "semantic append requires authoritative genesis"
                    ``semantic append requires authoritative genesis``
                testCase "recovery requires authoritative genesis" ``recovery requires authoritative genesis``
                testCase
                    "model reply closes its attempt and binds artifact and delivery atomically"
                    ``model reply closes its attempt and binds artifact and delivery atomically``
                testCase
                    "provider artifact cannot exceed its recorded admission capacity"
                    ``provider artifact cannot exceed its recorded admission capacity``
                testCase
                    "provider artifact recall scan bounds bytes before materializing payloads"
                    ``provider artifact recall scan bounds bytes before materializing payloads``
                testCase
                    "provider artifact continuation scan is bounded newest-first"
                    ``provider artifact continuation scan is bounded newest-first``
                testCase
                    "model attempt opens only for the current due head"
                    ``model attempt opens only for the current due head``
                testCase
                    "an open model attempt owns semantic input admission"
                    ``an open model attempt owns semantic input admission``
                testCase
                    "one due frontier admits only one physical model attempt"
                    ``one due frontier admits only one physical model attempt``
                testCase
                    "relational model progress cannot hide an open attempt with an incomplete transition"
                    ``relational model progress cannot hide an open attempt with an incomplete transition``
                testCase
                    "reply acceptance rejects contracts absent from the recorded catalog"
                    ``reply acceptance rejects contracts absent from the recorded catalog``
                testCase
                    "effect completion closes the open attempt with ToolResolved atomically"
                    ``effect completion closes the open attempt with ToolResolved atomically``
                testCase
                    "effect opening refuses a changed implementation binding before dispatch"
                    ``effect opening refuses a changed implementation binding before dispatch``
                testCase
                    "effect attempt must match the authoritative pending call"
                    ``effect attempt must match the authoritative pending call``
                testCase
                    "delivery remains pending until its sequence is acknowledged"
                    ``delivery remains pending until its sequence is acknowledged``
                testCase "semantic reads fail stop on a sequence gap" ``semantic reads fail stop on a sequence gap``
                testCase
                    "recovery repairs a logically corrupt snapshot from semantic history"
                    ``recovery repairs a logically corrupt snapshot from semantic history``
                testCase
                    "recovery repairs are fenced by store identity and semantic head"
                    ``recovery repairs are fenced by store identity and semantic head``
                testCase
                    "recovery validates pending delivery before repairing its snapshot"
                    ``recovery validates pending delivery before repairing its snapshot``
                testCase
                    "recovery requires every semantic Reply to have one accepted model attempt"
                    ``recovery requires every semantic Reply to have one accepted model attempt``
                testCase
                    "recovery rejects accepted model lineage anchored to the wrong frontier"
                    ``recovery rejects accepted model lineage anchored to the wrong frontier``
                testCase
                    "recovery rejects a terminal or open attempt bypassed by a non-Input event"
                    ``recovery rejects a terminal or open attempt bypassed by a non-Input event``
                testCase
                    "a quiescence barrier prevents a later model attempt"
                    ``a quiescence barrier prevents a later model attempt``
                testCase
                    "a quiescence barrier prevents a later tool effect attempt"
                    ``a quiescence barrier prevents a later tool effect attempt``
                testCase
                    "a quiescence barrier prevents later input admission"
                    ``a quiescence barrier prevents later input admission``
                testCase
                    "a quiescence barrier prevents a later no-effect tool outcome"
                    ``a quiescence barrier prevents a later no-effect tool outcome``
                testCase
                    "recovery rejects a stale quiescence barrier overtaken by semantic work"
                    ``recovery rejects a stale quiescence barrier overtaken by semantic work``
                testCase
                    "blocking effect reads prove the complete originating call lineage"
                    ``blocking effect reads prove the complete originating call lineage``
                testCase
                    "model attempt JSON contains only immutable dispatch lineage"
                    ``model attempt JSON contains only immutable dispatch lineage``
                testCase
                    "effect attempt JSON contains only immutable dispatch lineage"
                    ``effect attempt JSON contains only immutable dispatch lineage``
                testCase
                    "recovery rejects a failed model attempt with invalid authority lineage"
                    ``recovery rejects a failed model attempt with invalid authority lineage``
                testCase
                    "batched recovery validation preserves catalog and binding lineage failures"
                    ``batched recovery validation preserves catalog and binding lineage failures``
                testCase
                    "recovery rejects multiple failed or interrupted attempts for one logical model step"
                    ``recovery rejects multiple failed or interrupted attempts for one logical model step``
                testCase
                    "recovery rejects a persisted Refused outcome with MayStillRun"
                    ``recovery rejects a persisted Refused outcome with MayStillRun``
                testCase
                    "relational model progress rejects acceptance without reply lineage"
                    ``relational model progress rejects acceptance without reply lineage`` ]
          testList
              "integration"
              [ testCase
                    "recovery streams across multiple semantic and model-attempt pages"
                    ``recovery streams across multiple semantic and model-attempt pages`` ] ]
