module Galatea.Runtime.SchemaTests

open System
open System.IO
open System.Threading.Tasks
open Expecto
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private freshDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-store-test-" + Guid.NewGuid().ToString("N"))

let private statePath directory = Path.Combine(directory, "state.sqlite")

let private openReadWrite directory =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- statePath directory
    builder.Mode <- SqliteOpenMode.ReadWrite
    builder.Pooling <- false
    let connection = new SqliteConnection(builder.ToString())
    connection.Open()
    connection

let private schemaMetadata directory =
    use connection = openReadWrite directory
    use command = connection.CreateCommand()

    command.CommandText <-
        "SELECT schema_identity, schema_version, typeof(schema_version) FROM store_metadata WHERE singleton = 1;"

    use reader = command.ExecuteReader()
    Expect.isTrue (reader.Read()) "the singleton schema metadata row exists"
    let result = reader.GetString(0), reader.GetInt64(1), reader.GetString(2)
    Expect.isFalse (reader.Read()) "there is exactly one schema metadata row"
    result

let private expectFailure operation reason directory =
    function
    | Ok _ -> failtestf "%A unexpectedly succeeded" operation
    | Error error ->
        Expect.equal error.operation operation "the failed operation remains explicit"
        Expect.equal error.databasePath (statePath directory) "the failed database remains explicit"
        Expect.equal error.reason reason "the failure cause remains typed"

let ``create publishes one valid target database`` () =
    let directory = freshDirectory ()

    let created =
        Store.create directory
        |> Result.defaultWith (fun error -> failtestf "target create failed: %A" error)

    Expect.equal (Store.databasePath created) (statePath directory) "the handle names the published database"
    Expect.equal (schemaMetadata directory) ("galatea.agent-store", 1L, "integer") "identity and version are exact"

    let opened =
        Store.openExisting directory
        |> Result.defaultWith (fun error -> failtestf "target open failed: %A" error)

    Expect.equal (Store.databasePath opened) (statePath directory) "the published store opens immediately"

    Expect.sequenceEqual
        (Directory.GetFiles directory |> Array.map Path.GetFileName)
        [| "state.sqlite" |]
        "only the database is published"

let ``open never creates a missing target database`` () =
    let directory = freshDirectory ()

    Store.openExisting directory
    |> expectFailure StoreOperation.Open StoreFailure.Missing directory

    Expect.isFalse (Directory.Exists directory) "open does not create the store directory"

let ``create never overwrites an existing database`` () =
    let directory = freshDirectory ()
    Directory.CreateDirectory directory |> ignore
    let existing = [| 0uy; 1uy; 2uy; 3uy |]
    File.WriteAllBytes(statePath directory, existing)

    Store.create directory
    |> expectFailure StoreOperation.Create StoreFailure.AlreadyExists directory

    Expect.sequenceEqual (File.ReadAllBytes(statePath directory)) existing "create preserves the existing file"

let ``concurrent creators publish exactly one valid database`` () =
    let directory = freshDirectory ()

    let attempts =
        [| Task.Run(fun () -> Store.create directory)
           Task.Run(fun () -> Store.create directory) |]
        |> Task.WhenAll
        |> fun task -> task.GetAwaiter().GetResult()

    let successes =
        attempts
        |> Array.choose (function
            | Ok store -> Some store
            | Error _ -> None)

    let failures =
        attempts
        |> Array.choose (function
            | Error error -> Some error
            | Ok _ -> None)

    Expect.equal successes.Length 1 "one creator wins publication"
    Expect.equal failures.Length 1 "one creator loses publication"
    Expect.equal failures[0].reason StoreFailure.AlreadyExists "the losing create does not impersonate corruption"

    Store.openExisting directory
    |> Result.defaultWith (fun error -> failtestf "concurrent publication produced an invalid store: %A" error)
    |> ignore

let ``open requires the exact current target shape`` () =
    let directory = freshDirectory ()

    Store.create directory
    |> Result.defaultWith (fun error -> failtestf "target create failed: %A" error)
    |> ignore

    use connection = openReadWrite directory
    use command = connection.CreateCommand()
    command.CommandText <- "CREATE TABLE unexpected (id INTEGER NOT NULL PRIMARY KEY) STRICT;"
    command.ExecuteNonQuery() |> ignore
    connection.Close()

    Store.openExisting directory
    |> expectFailure StoreOperation.Open StoreFailure.UnsupportedSchema directory

let tests =
    testList
        "Galatea.Runtime.SchemaTests"
        [ testList
              "integration"
              [ testCase "create publishes one valid target database" ``create publishes one valid target database``
                testCase "open never creates a missing target database" ``open never creates a missing target database``
                testCase "create never overwrites an existing database" ``create never overwrites an existing database``
                testCase
                    "concurrent creators publish exactly one valid database"
                    ``concurrent creators publish exactly one valid database``
                testCase "open requires the exact current target shape" ``open requires the exact current target shape`` ] ]
