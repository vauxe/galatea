module Galatea.Runtime.StoreTests

open System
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
          "catalog_bindings" ] do
        Expect.contains names required (required + " exists")

    Expect.isFalse (Set.contains "events" names) "the old mixed event table is gone"
    Expect.isFalse (Set.contains "outbox" names) "queued commands are derived, not a second authority"
    Expect.equal (Store.schemaVersion dir) 1 "development keeps one current schema, not v2 compatibility"

let ``input commit is idempotent by principal and InputId`` () =
    let dir = tmpDir ()
    let event = input "same" "hello"
    let state1, _ = Decide.decide State.initial event

    Expect.equal (Store.commitInput dir 1000L event event state1) (InputCommitted(seq 1L)) "first input commits"

    Expect.equal
        (Store.commitInput dir 1001L event event state1)
        (InputDuplicate(seq 1L))
        "identical retry returns its sequence"

    let conflicting = input "same" "different"
    let conflictState, _ = Decide.decide State.initial conflicting

    Expect.equal
        (Store.commitInput dir 1002L conflicting conflicting conflictState)
        InputConflict
        "conflicting reuse is refused"

    Expect.equal (Store.readSemanticAfter dir (seq 0L) |> List.length) 1 "only one semantic event exists"

let ``input identity is bound to the raw payload while semantic history stores the admitted view`` () =
    let dir = tmpDir ()
    let raw = input "large" (String.replicate 10000 "x")
    let admitted = input "large" "content preview; full content: blob abc"
    let state1, _ = Decide.decide State.initial admitted

    Expect.equal
        (Store.commitInput dir 1000L raw admitted state1)
        (InputCommitted(seq 1L))
        "the raw identity and admitted semantic view commit together"

    Expect.equal
        (Store.checkInput dir raw)
        (Some(ExistingDuplicate(seq 1L)))
        "the same raw retry is recognized before context-sensitive admission"

    Expect.equal
        (Store.readSemanticAfter dir (seq 0L) |> List.map _.event)
        [ admitted ]
        "semantic history contains only the admitted lossless view"

    let differentRaw = input "large" (String.replicate 9999 "x")

    Expect.equal
        (Store.checkInput dir differentRaw)
        (Some ExistingConflict)
        "reusing the identity for different raw content is refused"

let ``genesis is authoritative in SQLite`` () =
    let dir = tmpDir ()

    let record =
        { roleIdentity = "default"
          projectIdentity = "/project"
          constitutionSource = "/role/constitution.md"
          constitution = "constitution"
          constitutionDigest = Digest "constitution-digest"
          profileSource = Some "/role/profile.md"
          profile = Some "profile"
          profileDigest = Some(Digest "profile-digest")
          createdAt = Instant 1000L }

    Store.createGenesis dir record State.initial
    Expect.equal (Store.readGenesis dir) (Some record) "the exact genesis record is authoritative"
    Store.createGenesis dir record State.initial

    let conflict =
        { record with
            projectIdentity = "/other" }

    Expect.throws (fun () -> Store.createGenesis dir conflict State.initial) "conflicting genesis is refused"

let ``model reply closes its attempt and binds artifact and delivery atomically`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let state1, _ = Decide.decide State.initial event
    Store.commitInput dir 1000L event event state1 |> ignore

    let attempt =
        { id = "model-1"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir attempt
    let reply = Reply(turn 1L, [ ReplyPart.Content(Text "hello") ])
    let state2, _ = Decide.decide state1 reply

    let sequence =
        Store.acceptModelReply dir attempt.id 1001L reply state2 (Some "provider-private")

    Expect.equal sequence (seq 2L) "reply commits next"

    let stored = Store.readModelAttempts dir |> List.exactlyOne
    Expect.equal stored.status ModelAccepted "attempt is accepted"
    Expect.equal stored.replySeq (Some(seq 2L)) "attempt points to its reply"

    Expect.equal
        (Store.tryReadProviderArtifact dir (seq 2L) |> Option.map _.artifact)
        (Some "provider-private")
        "artifact is operational"

    Expect.equal (Store.pendingDeliveries dir |> List.map _.sequence) [ seq 2L ] "delivery is owed after commit"

let ``model attempt opens only for the current due frontier`` () =
    let attempt basedOn =
        { id = Guid.NewGuid().ToString "N"
          basedOn = basedOn
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    let resting = tmpDir ()

    Expect.throws
        (fun () -> Store.openModelAttempt resting (attempt (seq 0L)))
        "a resting state cannot acquire a model attempt"

    let due = tmpDir ()
    let event = input "one" "hello"
    let state1, _ = Decide.decide State.initial event
    Store.commitInput due 1000L event event state1 |> ignore

    Expect.throws
        (fun () -> Store.openModelAttempt due (attempt (seq 0L)))
        "an attempt cannot claim a stale observation frontier"

    Store.openModelAttempt due (attempt (seq 1L))

    Expect.throws
        (fun () -> Store.openModelAttempt due (attempt (seq 1L)))
        "one semantic step cannot have two simultaneous model attempts"

let ``reply acceptance rejects malformed call ids and contracts absent from the recorded catalog`` () =
    let attempt id =
        { id = id
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    let reject id part =
        let dir = tmpDir ()
        let inputEvent = input "one" "hello"
        let state1, _ = Decide.decide State.initial inputEvent
        Store.commitInput dir 1000L inputEvent inputEvent state1 |> ignore
        let opened = attempt id
        Store.openModelAttempt dir opened
        let reply = Reply(turn 1L, [ part ])
        let state2, _ = Decide.decide state1 reply
        Expect.throws (fun () -> Store.acceptModelReply dir id 1001L reply state2 None |> ignore) "reply is refused"
        Expect.equal (Store.readSemanticAfter dir (seq 0L) |> List.length) 1 "no invalid reply was appended"
        Expect.equal (Store.readModelAttempts dir |> List.exactlyOne |> _.status) ModelOpen "attempt stays open"

    let offered = contract "first"
    reject "wrong-id" (ReplyPart.ToolCall(ToolCallId(seq 99L, 0), offered.contract, ToolArgs "{}"))

    let absent = ToolDefinition.create (ToolName "absent") "not offered" None
    reject "absent-contract" (ReplyPart.ToolCall(ToolCallId(seq 2L, 0), absent.contract, ToolArgs "{}"))

let ``effect completion closes the open attempt with ToolResolved atomically`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1, _ = Decide.decide State.initial inputEvent
    Store.commitInput dir 1000L inputEvent inputEvent state1 |> ignore

    let definition = contract "first"

    let modelAttempt =
        { id = "model-1"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir modelAttempt

    let callId = ToolCallId(seq 2L, 0)

    let reply =
        Reply(turn 1L, [ ReplyPart.ToolCall(callId, definition.contract, ToolArgs "{}") ])

    let state2, _ = Decide.decide state1 reply
    Store.acceptModelReply dir modelAttempt.id 1001L reply state2 None |> ignore

    let attempt =
        { callId = callId
          contract = definition.contract
          args = ToolArgs "{}"
          implementationDigest = Digest "implementation:first"
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          status = EffectOpen
          outcome = None }

    Expect.equal (Store.openEffectAttempt dir attempt) EffectAttemptOpened "attempt opens once"
    Expect.equal (Store.openEffectAttempt dir attempt) (EffectAttemptExists attempt) "an open attempt is never reopened"

    let outcome = Returned [ Text "done" ]
    let resolution = ToolResolved(callId, outcome)
    let state3, _ = Decide.decide state2 resolution
    Expect.equal (Store.completeEffect dir 1002L callId outcome state3) (seq 3L) "resolution commits next"

    let terminal = Store.tryReadEffectAttempt dir callId |> Option.get
    Expect.equal terminal.status EffectTerminal "attempt is terminal"
    Expect.equal terminal.outcome (Some outcome) "the semantic and operational outcomes agree"

let ``effect opening refuses a changed implementation binding before dispatch`` () =
    let dir = tmpDir ()
    let definition = contract "first"

    let inputEvent = input "one" "go"
    let state1, _ = Decide.decide State.initial inputEvent
    Store.commitInput dir 1000L inputEvent inputEvent state1 |> ignore

    let modelAttempt =
        { id = "model-1"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir modelAttempt
    let callId = ToolCallId(seq 2L, 0)

    let reply =
        Reply(turn 1L, [ ReplyPart.ToolCall(callId, definition.contract, ToolArgs "{}") ])

    let state2, _ = Decide.decide state1 reply
    Store.acceptModelReply dir modelAttempt.id 1001L reply state2 None |> ignore

    let attempt =
        { callId = callId
          contract = definition.contract
          args = ToolArgs "{}"
          implementationDigest = Digest "new-implementation"
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          status = EffectOpen
          outcome = None }

    Expect.equal
        (Store.openEffectAttempt dir attempt)
        (EffectBindingChanged(Digest "implementation:first", Digest "new-implementation"))
        "a changed implementation is refused before an effect attempt opens"

let ``effect attempt must match the authoritative pending call`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1, _ = Decide.decide State.initial inputEvent
    Store.commitInput dir 1000L inputEvent inputEvent state1 |> ignore

    let modelAttempt =
        { id = "model-1"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir modelAttempt
    let definition = contract "first"
    let callId = ToolCallId(seq 2L, 0)

    let reply =
        Reply(turn 1L, [ ReplyPart.ToolCall(callId, definition.contract, ToolArgs "{\"expected\":true}") ])

    let state2, _ = Decide.decide state1 reply
    Store.acceptModelReply dir modelAttempt.id 1001L reply state2 None |> ignore

    let mismatched =
        { callId = callId
          contract = definition.contract
          args = ToolArgs "{\"expected\":false}"
          implementationDigest = Digest "impl"
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          status = EffectOpen
          outcome = None }

    Expect.throws
        (fun () -> Store.openEffectAttempt dir mismatched |> ignore)
        "different arguments cannot become the attempt authority for the pending call"

let ``delivery remains pending until its sequence is acknowledged`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let state1, _ = Decide.decide State.initial event
    Store.commitInput dir 1000L event event state1 |> ignore

    let attempt =
        { id = "model-1"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir attempt
    let reply = Reply(turn 1L, [ ReplyPart.Content(Text "hello") ])
    let state2, _ = Decide.decide state1 reply
    let replySeq = Store.acceptModelReply dir attempt.id 1001L reply state2 None
    Store.markDelivered dir replySeq
    Expect.isEmpty (Store.pendingDeliveries dir) "acknowledged output is not redelivered"

let ``semantic reads fail stop on a sequence gap`` () =
    let dir = tmpDir ()
    let first = input "one" "first"
    let state1, _ = Decide.decide State.initial first
    Store.commitInput dir 1000L first first state1 |> ignore
    let second = input "two" "second"
    let state2, _ = Decide.decide state1 second
    Store.commitInput dir 1001L second second state2 |> ignore

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "DELETE FROM inputs WHERE seq=1; DELETE FROM semantic_events WHERE seq=1;"
    command.ExecuteNonQuery() |> ignore

    Expect.throws
        (fun () -> Store.readSemanticAfter dir (seq 0L) |> ignore)
        "a gap cannot be presented as a continuous agent history"

let ``recovery repairs a logically corrupt snapshot from semantic history`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let correct, _ = Decide.decide State.initial event
    Store.commitInput dir 1000L event event correct |> ignore

    let corrupt = { correct with modelCallOwed = false }

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "UPDATE snapshots SET state_json=@state WHERE id=1;"
    command.Parameters.AddWithValue("@state", Json.serialize corrupt) |> ignore
    command.ExecuteNonQuery() |> ignore

    let watermark, recovered = Persistence.recover dir (fun () -> State.initial)
    Expect.equal watermark (seq 1L) "recovery reaches the semantic head"
    Expect.equal recovered correct "semantic history, not the snapshot projection, defines state"
    Expect.equal (Store.readSnapshot dir |> Option.map _.state) (Some correct) "the projection is repaired"

let ``operational status columns cannot contradict their durable records`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let state1, _ = Decide.decide State.initial event
    Store.commitInput dir 1000L event event state1 |> ignore

    let attempt =
        { id = "model-1"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir attempt
    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "UPDATE model_attempts SET status='Failed' WHERE id='model-1';"
    command.ExecuteNonQuery() |> ignore

    Expect.throws (fun () -> Store.readModelAttempts dir |> ignore) "contradictory operational evidence must fail stop"

let tests =
    testList
        "Galatea.Runtime.StoreTests"
        [ testList
              "unit"
              [ testCase
                    "the only development schema separates semantic and operational records"
                    ``the only development schema separates semantic and operational records``
                testCase
                    "input commit is idempotent by principal and InputId"
                    ``input commit is idempotent by principal and InputId``
                testCase
                    "input identity is bound to the raw payload while semantic history stores the admitted view"
                    ``input identity is bound to the raw payload while semantic history stores the admitted view``
                testCase "genesis is authoritative in SQLite" ``genesis is authoritative in SQLite``
                testCase
                    "model reply closes its attempt and binds artifact and delivery atomically"
                    ``model reply closes its attempt and binds artifact and delivery atomically``
                testCase
                    "model attempt opens only for the current due frontier"
                    ``model attempt opens only for the current due frontier``
                testCase
                    "reply acceptance rejects malformed call ids and contracts absent from the recorded catalog"
                    ``reply acceptance rejects malformed call ids and contracts absent from the recorded catalog``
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
                    "operational status columns cannot contradict their durable records"
                    ``operational status columns cannot contradict their durable records`` ] ]
