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
          "binding_sets"
          "catalog_bindings" ] do
        Expect.contains names required (required + " exists")

    Expect.isFalse (Set.contains "events" names) "the old mixed event table is gone"
    Expect.isFalse (Set.contains "outbox" names) "queued commands are derived, not a second authority"
    Expect.equal (Store.schemaVersion dir) 1 "development keeps one current schema, not migration versions"

let ``input commit is idempotent by principal and InputId`` () =
    let dir = tmpDir ()
    let event = input "same" "hello"
    let state1, _ = Decide.decide State.initial (semanticInput event)

    Expect.equal (Store.commitInput dir 1000L event event.content state1) (InputCommitted(seq 1L)) "first input commits"

    Expect.equal
        (Store.commitInput dir 1001L event event.content state1)
        (InputDuplicate(seq 1L))
        "identical retry returns its sequence"

    let conflicting = input "same" "different"
    let conflictState, _ = Decide.decide State.initial (semanticInput conflicting)

    Expect.equal
        (Store.commitInput dir 1002L conflicting conflicting.content conflictState)
        InputConflict
        "conflicting reuse is refused"

    Expect.equal (Store.readSemanticAfter dir (seq 0L) |> List.length) 1 "only one semantic event exists"

let ``input identity is bound to the raw payload while semantic history stores the admitted view`` () =
    let dir = tmpDir ()
    let raw = input "large" (String.replicate 10000 "x")
    let admitted = input "large" "content preview; full content: blob abc"
    let state1, _ = Decide.decide State.initial (semanticInput admitted)

    Expect.equal
        (Store.commitInput dir 1000L raw admitted.content state1)
        (InputCommitted(seq 1L))
        "the raw identity and admitted semantic view commit together"

    Expect.equal
        (Store.checkInput dir raw)
        (Some(ExistingDuplicate(seq 1L)))
        "the same raw retry is recognized before context-sensitive admission"

    Expect.equal
        (Store.readSemanticAfter dir (seq 0L) |> List.map _.event)
        [ semanticInput admitted ]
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
    let state1, _ = Decide.decide State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content state1 |> ignore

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
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir attempt
    let parts = [ ReplyPart.Content(Text "hello") ]
    let reply = Reply parts
    let state2, _ = Decide.decide state1 reply

    let sequence =
        Store.acceptModelReply dir attempt.id 1001L parts state2 (Some "provider-private")

    Expect.equal sequence (seq 2L) "reply commits next"

    let stored = Store.readModelAttempts dir |> List.exactlyOne
    Expect.equal stored.status ModelAccepted "attempt is accepted"
    Expect.equal stored.replySeq (Some(seq 2L)) "attempt points to its reply"

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT reply_seq FROM model_attempts WHERE id='model-1';"
    Expect.equal (command.ExecuteScalar() |> Convert.ToInt64) 2L "reply lineage is a relational fact, not JSON only"

    Expect.equal
        (Store.tryReadProviderArtifact dir (seq 2L) |> Option.map _.artifact)
        (Some "provider-private")
        "artifact is operational"

    Expect.equal (Store.pendingDeliveries dir |> List.map _.sequence) [ seq 2L ] "delivery is owed after commit"

let ``model attempt opens only for the current due head`` () =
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
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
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
    let state1, _ = Decide.decide State.initial (semanticInput event)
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
    let state1, _ = Decide.decide State.initial (semanticInput first)
    Store.commitInput dir 1000L first first.content state1 |> ignore

    let opened =
        { id = "model-exact-head"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir opened

    let second = input "two" "second"
    let state2, _ = Decide.decide state1 (semanticInput second)

    Expect.throws
        (fun () -> Store.commitInput dir 1001L second second.content state2 |> ignore)
        "input cannot enter semantic history while a model attempt owns the current head"

    Expect.equal
        (Store.readSemanticAfter dir (seq 0L) |> List.map _.event)
        [ semanticInput first ]
        "the rejected input remains outside semantic history"

    Store.failModelAttempt dir opened.id "provider unavailable"

    Expect.equal
        (Store.commitInput dir 1002L second second.content state2)
        (InputCommitted(seq 2L))
        "input after a durable model pause is an explicit continuation"

let ``reply acceptance rejects contracts absent from the recorded catalog`` () =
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
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    let reject id part =
        let dir = tmpDir ()
        let inputEvent = input "one" "hello"
        let state1, _ = Decide.decide State.initial (semanticInput inputEvent)
        Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore
        let opened = attempt id
        Store.openModelAttempt dir opened
        let parts = [ part ]
        let reply = Reply parts
        let state2, _ = Decide.decide state1 reply
        Expect.throws (fun () -> Store.acceptModelReply dir id 1001L parts state2 None |> ignore) "reply is refused"
        Expect.equal (Store.readSemanticAfter dir (seq 0L) |> List.length) 1 "no invalid reply was appended"
        Expect.equal (Store.readModelAttempts dir |> List.exactlyOne |> _.status) ModelOpen "attempt stays open"

    let absent = ToolDefinition.create (ToolName "absent") "not offered" None
    reject "absent-contract" (ReplyPart.ToolCall(absent.contract, ToolArgs "{}"))

let ``effect completion closes the open attempt with ToolResolved atomically`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1, _ = Decide.decide State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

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
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir modelAttempt

    let callId = ToolCallId(seq 2L, 0)

    let parts = [ ReplyPart.ToolCall(definition.contract, ToolArgs "{}") ]
    let reply = Reply parts

    let state2, _ = Decide.decide state1 reply
    Store.acceptModelReply dir modelAttempt.id 1001L parts state2 None |> ignore

    let attempt =
        { callId = callId
          contract = definition.contract
          args = ToolArgs "{}"
          implementationDigest = Digest "implementation:first"
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          bindingSetDigest = toolActivation.bindingSetDigest
          outcome = None
          quiescence = MayStillRun }

    Expect.equal (Store.openEffectAttempt dir attempt) EffectAttemptOpened "attempt opens once"
    Expect.equal (Store.openEffectAttempt dir attempt) (EffectAttemptExists attempt) "an open attempt is never reopened"

    let outcome = ToolOutcome.returned [ Text "done" ]
    let resolution = ToolResolved(callId, outcome)
    let state3, _ = Decide.decide state2 resolution
    Expect.equal (Store.completeEffect dir 1002L callId outcome ProvenStopped state3) (seq 3L) "resolution commits next"

    let terminal = Store.tryReadEffectAttempt dir callId |> Option.get
    Expect.equal terminal.outcome (Some outcome) "the semantic and operational outcomes agree"
    Expect.equal terminal.quiescence ProvenStopped "the target is proven stopped"

let ``effect opening refuses a changed implementation binding before dispatch`` () =
    let dir = tmpDir ()
    let definition = contract "first"

    let inputEvent = input "one" "go"
    let state1, _ = Decide.decide State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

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
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir modelAttempt
    let callId = ToolCallId(seq 2L, 0)

    let parts = [ ReplyPart.ToolCall(definition.contract, ToolArgs "{}") ]
    let reply = Reply parts

    let state2, _ = Decide.decide state1 reply
    Store.acceptModelReply dir modelAttempt.id 1001L parts state2 None |> ignore

    let attempt =
        { callId = callId
          contract = definition.contract
          args = ToolArgs "{}"
          implementationDigest = Digest "new-implementation"
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          bindingSetDigest = toolActivation.bindingSetDigest
          outcome = None
          quiescence = MayStillRun }

    Expect.equal
        (Store.openEffectAttempt dir attempt)
        (EffectBindingChanged(Digest "implementation:first", Digest "new-implementation"))
        "a changed implementation is refused before an effect attempt opens"

let ``effect attempt must match the authoritative pending call`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "go"
    let state1, _ = Decide.decide State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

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
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir modelAttempt
    let definition = contract "first"
    let callId = ToolCallId(seq 2L, 0)

    let parts =
        [ ReplyPart.ToolCall(definition.contract, ToolArgs "{\"expected\":true}") ]

    let reply = Reply parts

    let state2, _ = Decide.decide state1 reply
    Store.acceptModelReply dir modelAttempt.id 1001L parts state2 None |> ignore

    let mismatched =
        { callId = callId
          contract = definition.contract
          args = ToolArgs "{\"expected\":false}"
          implementationDigest = Digest "impl"
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          bindingSetDigest = toolActivation.bindingSetDigest
          outcome = None
          quiescence = MayStillRun }

    Expect.throws
        (fun () -> Store.openEffectAttempt dir mismatched |> ignore)
        "different arguments cannot become the attempt authority for the pending call"

let ``delivery remains pending until its sequence is acknowledged`` () =
    let dir = tmpDir ()
    let event = input "one" "hello"
    let state1, _ = Decide.decide State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content state1 |> ignore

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
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir attempt
    let parts = [ ReplyPart.Content(Text "hello") ]
    let reply = Reply parts
    let state2, _ = Decide.decide state1 reply
    let replySeq = Store.acceptModelReply dir attempt.id 1001L parts state2 None
    Store.markDelivered dir replySeq
    Expect.isEmpty (Store.pendingDeliveries dir) "acknowledged output is not redelivered"

let ``semantic reads fail stop on a sequence gap`` () =
    let dir = tmpDir ()
    let first = input "one" "first"
    let state1, _ = Decide.decide State.initial (semanticInput first)
    Store.commitInput dir 1000L first first.content state1 |> ignore
    let second = input "two" "second"
    let state2, _ = Decide.decide state1 (semanticInput second)
    Store.commitInput dir 1001L second second.content state2 |> ignore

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
    let correct, _ = Decide.decide State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content correct |> ignore

    let corrupt = { correct with phase = Rest }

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
    let state1, _ = Decide.decide State.initial (semanticInput event)
    Store.commitInput dir 1000L event event.content state1 |> ignore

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
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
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
                    "model attempt opens only for the current due head"
                    ``model attempt opens only for the current due head``
                testCase
                    "an open model attempt owns semantic input admission"
                    ``an open model attempt owns semantic input admission``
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
                    "operational status columns cannot contradict their durable records"
                    ``operational status columns cannot contradict their durable records`` ] ]
