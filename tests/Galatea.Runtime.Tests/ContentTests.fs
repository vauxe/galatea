module Galatea.Runtime.ContentTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private maxBytes = 1024L * 1024L

let private createStore () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-content-test-" + Guid.NewGuid().ToString("N"))

    let store =
        Store.create directory
        |> Result.defaultWith (fun error -> failtestf "target create failed: %A" error)

    directory, store

let private createAgent () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-content-agent-test-" + Guid.NewGuid().ToString("N"))

    let exact value =
        ExactText.tryCreate maxBytes value
        |> Result.defaultWith (fun error -> failtestf "exact text failed: %A" error)

    let seedSource =
        exact "/agent/seed.md"
        |> NonBlankText.tryCreate
        |> Result.defaultWith (fun error -> failtestf "seed source failed: %A" error)

    let creation: AgentCreation =
        { seed = exact "Content collection test."
          seedSource = seedSource
          defaultWorkingDirectory = seedSource
          createdAt = Instant 1L
          contentLimits =
            { maxParts = 8
              maxInlineUtf8Bytes = maxBytes
              maxReferencedBytes = maxBytes
              maxPreviewUtf8Bytes = 1024L } }

    directory,
    Agent.create directory creation
    |> Result.defaultWith (fun error -> failtestf "%A" error)

let private digestOf bytes =
    ContentDigest.compute maxBytes bytes
    |> Result.defaultWith (fun error -> failtestf "test content digest failed: %A" error)

let private reference digest mediaType byteLength =
    ExactContentRef.tryCreate digest mediaType byteLength None
    |> Result.defaultWith (fun error -> failtestf "test content reference failed: %A" error)

let private contentPath directory digest =
    Path.Combine(directory, "content", ContentDigest.toText digest)

let private expectFailure operation digest reason (result: Result<'value, ContentError>) =
    match result with
    | Ok _ -> failtestf "%A unexpectedly succeeded" operation
    | Error error ->
        Expect.equal error.operation operation "the content operation remains explicit"
        Expect.equal error.digest digest "the addressed content remains explicit"
        Expect.equal error.reason reason "the content failure remains typed"

let private openReadWrite store =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath store
    builder.Mode <- SqliteOpenMode.ReadWrite
    builder.Pooling <- false
    let connection = new SqliteConnection(builder.ToString())
    connection.Open()

    use configuration = connection.CreateCommand()
    configuration.CommandText <- "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;"
    configuration.ExecuteNonQuery() |> ignore
    connection

let ``publish deduplicates and reads exact raw bytes`` () =
    let directory, store = createStore ()
    let bytes = [| 0uy; 1uy; 2uy; 3uy |]

    let first =
        Content.publish maxBytes store "image/png" bytes
        |> Result.defaultWith (fun error -> failtestf "content publication failed: %A" error)

    let second =
        Content.publish maxBytes store "image/png" bytes
        |> Result.defaultWith (fun error -> failtestf "duplicate publication failed: %A" error)

    Expect.equal second first "the same typed bytes have one reference"
    Expect.equal (ExactContentRef.digest first) (digestOf bytes) "the address covers the raw bytes"
    Expect.equal (ExactContentRef.mediaType first) "image/png" "the catalog retains the media type"
    Expect.equal (ExactContentRef.byteLength first) 4L "the catalog retains the exact length"

    Expect.sequenceEqual
        (File.ReadAllBytes(contentPath directory (ExactContentRef.digest first)))
        bytes
        "the file is raw content"

    Content.validate maxBytes store first
    |> Result.defaultWith (fun error -> failtestf "content validation failed: %A" error)

    let read =
        Content.read maxBytes store first
        |> Result.defaultWith (fun error -> failtestf "content read failed: %A" error)

    Expect.sequenceEqual read bytes "the validated read returns exact bytes"

    use connection = openReadWrite store
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT COUNT(*) FROM content_objects;"
    Expect.equal (command.ExecuteScalar() |> Convert.ToInt64) 1L "deduplication records one catalog row"

let ``a registered digest cannot be relabelled`` () =
    let _, store = createStore ()
    let bytes = [| 1uy; 2uy; 3uy |]

    let published =
        Content.publish maxBytes store "image/png" bytes
        |> Result.defaultWith (fun error -> failtestf "content publication failed: %A" error)

    let relabelled =
        reference (ExactContentRef.digest published) "image/jpeg" (ExactContentRef.byteLength published)

    Content.read maxBytes store relabelled
    |> expectFailure ContentOperation.Read (Some(ExactContentRef.digest published)) ContentFailure.ReferenceMismatch

let ``missing and corrupt registered content fail visibly`` () =
    let corruptDirectory, corruptStore = createStore ()
    let bytes = [| 1uy; 2uy; 3uy |]

    let corruptReference =
        Content.publish maxBytes corruptStore "application/octet-stream" bytes
        |> Result.defaultWith (fun error -> failtestf "content publication failed: %A" error)

    File.WriteAllBytes(contentPath corruptDirectory (ExactContentRef.digest corruptReference), [| 9uy |])

    Content.read maxBytes corruptStore corruptReference
    |> expectFailure ContentOperation.Read (Some(ExactContentRef.digest corruptReference)) ContentFailure.Corrupt

    let missingDirectory, missingStore = createStore ()

    let missingReference =
        Content.publish maxBytes missingStore "application/octet-stream" bytes
        |> Result.defaultWith (fun error -> failtestf "content publication failed: %A" error)

    File.Delete(contentPath missingDirectory (ExactContentRef.digest missingReference))

    Content.validate maxBytes missingStore missingReference
    |> expectFailure ContentOperation.Validate (Some(ExactContentRef.digest missingReference)) ContentFailure.Missing

let ``publish registers an exact orphan left before catalog commit`` () =
    let directory, store = createStore ()
    let bytes = [| 4uy; 5uy; 6uy |]
    let digest = digestOf bytes
    let contentDirectory = Path.Combine(directory, "content")
    Directory.CreateDirectory contentDirectory |> ignore
    File.WriteAllBytes(contentPath directory digest, bytes)

    let published =
        Content.publish maxBytes store "application/octet-stream" bytes
        |> Result.defaultWith (fun error -> failtestf "orphan recovery failed: %A" error)

    Expect.equal (ExactContentRef.digest published) digest "the exact orphan keeps its address"

    Content.validate maxBytes store published
    |> Result.defaultWith (fun error -> failtestf "registered orphan is invalid: %A" error)

let ``collection removes only unregistered content`` () =
    let directory, store = createStore ()
    let retainedBytes = [| 1uy; 1uy; 2uy; 3uy |]

    let retained =
        Content.publish maxBytes store "application/octet-stream" retainedBytes
        |> Result.defaultWith (fun error -> failtestf "content publication failed: %A" error)

    let orphanBytes = [| 8uy; 9uy |]
    let orphanDigest = digestOf orphanBytes
    File.WriteAllBytes(contentPath directory orphanDigest, orphanBytes)

    let collected =
        Content.collectOrphan store orphanDigest
        |> Result.defaultWith (fun error -> failtestf "orphan collection failed: %A" error)

    Expect.isTrue collected "the named orphan is collected"
    Expect.isFalse (File.Exists(contentPath directory orphanDigest)) "the orphan is gone"

    let registeredCollected =
        Content.collectOrphan store (ExactContentRef.digest retained)
        |> Result.defaultWith (fun error -> failtestf "registered-content collection check failed: %A" error)

    Expect.isFalse registeredCollected "a catalog row retains its content"

    Expect.isTrue (File.Exists(contentPath directory (ExactContentRef.digest retained))) "registered content remains"

let ``collection waits behind the publication transaction`` () =
    let directory, store = createStore ()
    let bytes = [| 5uy; 4uy; 3uy; 2uy |]
    let digest = digestOf bytes
    let contentDirectory = Path.Combine(directory, "content")
    Directory.CreateDirectory contentDirectory |> ignore
    File.WriteAllBytes(contentPath directory digest, bytes)

    use connection = openReadWrite store
    use transaction = connection.BeginTransaction(false)
    use insert = connection.CreateCommand()
    insert.Transaction <- transaction

    insert.CommandText <-
        "INSERT INTO content_objects(digest, media_type, byte_length) VALUES (@digest, @media_type, @byte_length);"

    insert.Parameters.AddWithValue("@digest", ContentDigest.toText digest) |> ignore

    insert.Parameters.AddWithValue("@media_type", "application/octet-stream")
    |> ignore

    insert.Parameters.AddWithValue("@byte_length", int64 bytes.Length) |> ignore
    insert.ExecuteNonQuery() |> ignore

    use started = new ManualResetEventSlim(false)

    let collection =
        Task.Run(fun () ->
            started.Set()
            Content.collectOrphan store digest)

    Expect.isTrue (started.Wait(TimeSpan.FromSeconds 2.0)) "the collector starts"
    Thread.Sleep 100
    Expect.isFalse collection.IsCompleted "the collector cannot cross the publication transaction"
    transaction.Commit()

    let collected =
        collection.GetAwaiter().GetResult()
        |> Result.defaultWith (fun error -> failtestf "collection failed after publication: %A" error)

    Expect.isFalse collected "committed content is not collectible"

    Expect.isTrue (File.Exists(contentPath directory digest)) "the committed publication survives collection"

let ``bounded collection removes unreachable catalog and crash orphans only`` () =
    let directory, agent = createAgent ()
    let store = Agent.store agent
    let retainedBytes = Utf8.encode "retained exact bytes"

    let retained =
        Content.publish maxBytes store "application/octet-stream" retainedBytes
        |> Result.defaultWith (fun error -> failtestf "retained publication failed: %A" error)

    let admissionLimits =
        AdmissionLimits.tryCreate
            { maxParts = 8
              maxInlineUtf8Bytes = maxBytes
              maxReferencedBytes = maxBytes
              maxPreviewUtf8Bytes = 1024L }
            8
            8
            10_000_000L
            100_000L
        |> Result.defaultWith (fun error -> failtestf "admission limits failed: %A" error)

    let source =
        EventSource.tryCreate "test" "content-collection" None
        |> Result.defaultWith (fun error -> failtestf "event source failed: %A" error)

    let occurrence: EventOccurrence =
        { upstreamIdentity =
            UpstreamIdentity.tryCreate "retained-reference"
            |> Result.defaultWith (fun error -> failtestf "upstream identity failed: %A" error)
          thread = Agent.defaultThread agent
          source = source
          kind = EventKind.Input
          content = [ AgentContent.Reference retained ]
          admittedAt = Instant 2L }

    Admission.admit admissionLimits agent occurrence
    |> Result.defaultWith (fun error -> failtestf "reference admission failed: %A" error)
    |> ignore

    let unreachable =
        Content.publish maxBytes store "application/octet-stream" (Utf8.encode "unreachable")
        |> Result.defaultWith (fun error -> failtestf "unreachable publication failed: %A" error)

    let crashOrphan =
        Content.publish maxBytes store "application/octet-stream" (Utf8.encode "crash orphan")
        |> Result.defaultWith (fun error -> failtestf "crash-orphan publication failed: %A" error)

    use connection = openReadWrite store
    use removeCatalog = connection.CreateCommand()
    removeCatalog.CommandText <- "DELETE FROM content_objects WHERE digest = @digest;"

    removeCatalog.Parameters.AddWithValue("@digest", crashOrphan |> ExactContentRef.digest |> ContentDigest.toText)
    |> ignore

    removeCatalog.ExecuteNonQuery() |> ignore
    connection.Close()

    let limits =
        ContentCollectionLimits.tryCreate 16 16 64
        |> Result.defaultWith (fun error -> failtestf "collection limits failed: %A" error)

    let collected =
        Content.collect limits store
        |> Result.defaultWith (fun error -> failtestf "content collection failed: %A" error)

    Expect.isGreaterThanOrEqual (ContentCollection.removedObjects collected) 1 "catalog garbage is removed"
    Expect.isGreaterThanOrEqual (ContentCollection.removedFiles collected) 2 "file garbage is removed"

    Expect.isFalse
        (File.Exists(contentPath directory (ExactContentRef.digest unreachable)))
        "the unreachable catalog object is removed"

    Expect.isFalse
        (File.Exists(contentPath directory (ExactContentRef.digest crashOrphan)))
        "an orphan left after catalog commit interruption is recovered"

    Expect.isTrue
        (File.Exists(contentPath directory (ExactContentRef.digest retained)))
        "a pending event keeps its referenced bytes"

    Content.validate maxBytes store retained
    |> Result.defaultWith (fun error -> failtestf "retained reference became invalid: %A" error)

let tests =
    testList
        "Galatea.Runtime.ContentTests"
        [ testList
              "integration"
              [ testCase
                    "publish deduplicates and reads exact raw bytes"
                    ``publish deduplicates and reads exact raw bytes``
                testCase "a registered digest cannot be relabelled" ``a registered digest cannot be relabelled``
                testCase
                    "missing and corrupt registered content fail visibly"
                    ``missing and corrupt registered content fail visibly``
                testCase
                    "publish registers an exact orphan left before catalog commit"
                    ``publish registers an exact orphan left before catalog commit``
                testCase "collection removes only unregistered content" ``collection removes only unregistered content``
                testCase
                    "collection waits behind the publication transaction"
                    ``collection waits behind the publication transaction``
                testCase
                    "bounded collection removes unreachable catalog and crash orphans only"
                    ``bounded collection removes unreachable catalog and crash orphans only`` ] ]
