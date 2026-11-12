module Galatea.Runtime.SerializationTests

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Microsoft.Data.Sqlite
open Expecto
open Galatea.Core

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private decode<'a> text =
    Utf8.encode text |> Serialization.decode<'a>

let private roundTrip value =
    Serialization.encode value |> Serialization.decode

let private limits =
    { maxParts = 8
      maxInlineUtf8Bytes = 64L
      maxReferencedBytes = 1024L
      maxPreviewUtf8Bytes = 64L }

let private temporary action =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-serialization-" + Guid.NewGuid().ToString("N"))

    try
        action directory
    finally
        if Directory.Exists directory then
            Directory.Delete(directory, true)

let tests =
    testList
        "serialization"
        [ testList
              "unit"
              [ testCase "image detail survives content serialization and counts against referenced limits"
                <| fun () ->
                    let reference =
                        ExactContentRef.tryCreate (ContentDigest.compute [| 1uy |]) "image/png" 1L None
                        |> ok

                    for detail in [ ImageDetail.High; ImageDetail.Original ] do
                        let content =
                            AgentContent.tryCreate limits [ ContentPart.Image(reference, detail) ] |> ok

                        Expect.equal (roundTrip content) content "detail is durable"

                        Expect.equal
                            (AgentContent.references content)
                            [ reference ]
                            "retention still tracks image bytes"

                        Expect.isError
                            (AgentContent.tryCreate
                                { limits with maxReferencedBytes = 0L }
                                [ ContentPart.Image(reference, detail) ])
                            "image details cannot bypass content limits"
                testCase "domain values restore through their validated constructors"
                <| fun () ->
                    for text in [ ""; "hello"; "中文 😀"; "\000\n\"" ] do
                        let exact = ExactText.tryCreate 64L text |> ok
                        let restored = roundTrip exact
                        Expect.equal restored exact "exact text survives"

                        Expect.equal
                            (ExactText.utf8ByteLength restored)
                            (int64 (Utf8.byteCount text))
                            "length is derived from bytes"

                        Expect.equal
                            (Serialization.encode exact |> Utf8.decode)
                            (JsonSerializer.Serialize text)
                            "text has no persisted length cache"

                    let session = SessionId.ofSelector "fixture" |> ok
                    let entry = EntryId.derive [ "fixture" ] |> ok
                    let call = CallId.derive [ "fixture" ] |> ok
                    let digest = ContentDigest.compute [| 1uy; 2uy |]
                    Expect.equal (roundTrip session) session "session"
                    Expect.equal (roundTrip entry) entry "entry"
                    Expect.equal (roundTrip call) call "call"
                    Expect.equal (roundTrip digest) digest "digest"
                    let reference = ExactContentRef.tryCreate digest "text/plain" 2L None |> ok
                    let body = AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok
                    Expect.equal (roundTrip body) body "nested validated values"

                testCase "malformed domain values cannot enter through stored JSON"
                <| fun () ->
                    for json in [ "null"; "\"invalid\""; "\"\"" ] do
                        Expect.throwsT<JsonException> (fun () -> decode<SessionId> json |> ignore) "session identity"
                        Expect.throwsT<JsonException> (fun () -> decode<EntryId> json |> ignore) "entry identity"
                        Expect.throwsT<JsonException> (fun () -> decode<CallId> json |> ignore) "call identity"
                        Expect.throwsT<JsonException> (fun () -> decode<ContentDigest> json |> ignore) "digest"

                    for json in [ "null"; "[]" ] do
                        Expect.throwsT<JsonException>
                            (fun () -> decode<AgentContent> json |> ignore)
                            "content must be nonempty"

                    for json in [ "null"; """{"Case":"ExactText","Fields":["longer text",1]}""" ] do
                        Expect.throwsT<JsonException>
                            (fun () -> decode<ExactText> json |> ignore)
                            "forged length cannot survive"

                    let restored = decode<ExactText> "\"a much longer actual text\""

                    Expect.isError
                        (AgentContent.tryCreate { limits with maxInlineUtf8Bytes = 10L } [ ContentPart.Text restored ])
                        "limits use actual bytes"

                    let digest = ContentDigest.compute [||] |> ContentDigest.toText

                    for media, length in [ "", 0L; "text/plain", -1L ] do
                        let json =
                            JsonSerializer.Serialize
                                {| digest = digest
                                   mediaType = media
                                   byteLength = length
                                   preview = (None: string option) |}

                        Expect.throwsT<JsonException>
                            (fun () -> decode<ExactContentRef> json |> ignore)
                            "reference metadata is checked"

                testCase "tool results preserve the existing stored JSON without a content wrapper"
                <| fun () ->
                    let content =
                        AgentContent.tryCreate limits [ ContentPart.Text(ExactText.tryCreate 64L "fixture" |> ok) ]
                        |> ok

                    for body, json in
                        [ None, """{"Case":"Tool","Fields":[null]}"""
                          Some content, """{"Case":"Tool","Fields":[[{"Case":"Text","Fields":["fixture"]}]]}""" ] do
                        let value = InvocationOutput.Tool body
                        Expect.equal (decode<InvocationOutput> json) value "existing history remains readable"

                        Expect.equal
                            (Serialization.encode value |> Utf8.decode)
                            json
                            "stored representation stays identical"

                testCase "completion time and outcome share one persisted value"
                <| fun () ->
                    let pending: CallObservation =
                        { id = CallId.derive [ "fixture" ] |> ok
                          position = 1L
                          startedAt = Some(Instant 0L)
                          request = None
                          completion = None
                          usage = ModelUsage.unknown }

                    let completed =
                        { pending with
                            completion =
                                Some
                                    { at = Instant 1L
                                      outcome = CallOutcome.Returned(InvocationOutput.Tool None) } }

                    for observation in [ pending; completed ] do
                        Expect.equal (roundTrip observation) observation "observation round trip"
                        Expect.equal observation.completedAt.IsSome observation.outcome.IsSome "completion is atomic"

                    let json = JsonNode.Parse(Serialization.encode completed) |> nonNull
                    (json["completion"] |> nonNull).AsObject().Remove("outcome") |> ignore

                    Expect.throwsT<JsonException>
                        (fun () -> decode<CallObservation> (json.ToJsonString()) |> ignore)
                        "incomplete completion is rejected" ]
          testList
              "integration"
              [ testCase "occupied and incompatible stores are not reset"
                <| fun () ->
                    temporary (fun directory ->
                        do
                            use store = Store.openDirectory directory |> ok
                            Expect.isError (Store.openDirectory directory) "store ownership is exclusive"

                        let database = Path.Combine(directory, "agent.sqlite")

                        let updateDatabase sql =
                            use connection =
                                new SqliteConnection(
                                    SqliteConnectionStringBuilder(DataSource = database, Pooling = false).ToString()
                                )

                            connection.Open()
                            use command = connection.CreateCommand()
                            command.CommandText <- sql
                            command.ExecuteNonQuery() |> ignore

                        updateDatabase "PRAGMA user_version = 11;"

                        do
                            use reopened = Store.openDirectory directory |> ok

                            // SQLite reports the physical path, which differs from a linked temp directory on macOS.
                            Expect.isTrue
                                (File.Exists(Path.Combine(reopened.Directory, "agent.sqlite")))
                                "matching structure opens regardless of unused version metadata"

                        updateDatabase
                            "ALTER TABLE metadata DROP COLUMN format_version; ALTER TABLE metadata ADD COLUMN format_version INTEGER NOT NULL DEFAULT 1 CHECK (format_version = 1); PRAGMA wal_checkpoint(TRUNCATE);"

                        let before = File.ReadAllBytes database

                        Expect.isError
                            (Store.openDirectory directory)
                            "format 1 is refused before incompatible error records are read"

                        Expect.equal
                            (File.ReadAllBytes database)
                            before
                            "opening never migrates or resets incompatible data")
                testCase "store format mismatch with unchanged SQL is rejected before any store mutation"
                <| fun () ->
                    temporary (fun directory ->
                        do
                            use store = Store.openDirectory directory |> ok
                            ()

                        let database = Path.Combine(directory, "agent.sqlite")

                        do
                            use connection = new SqliteConnection($"Data Source={database};Pooling=False")
                            connection.Open()
                            use command = connection.CreateCommand()

                            command.CommandText <-
                                "PRAGMA ignore_check_constraints = ON; UPDATE metadata SET format_version = 9; PRAGMA wal_checkpoint(TRUNCATE);"

                            command.ExecuteNonQuery() |> ignore

                        let before = File.ReadAllBytes database

                        match Store.openDirectory directory with
                        | Ok store ->
                            (store :> IDisposable).Dispose()
                            failtest "incompatible store format was accepted"
                        | Error detail -> Expect.stringContains detail "Store format" "explicit compatibility failure"

                        Expect.equal (File.ReadAllBytes database) before "incompatible store remains unchanged")
                testCase "format 11 stores are refused without migration"
                <| fun () ->
                    temporary (fun directory ->
                        do
                            use store = Store.openDirectory directory |> ok
                            ()

                        let database = Path.Combine(directory, "agent.sqlite")

                        do
                            use connection = new SqliteConnection($"Data Source={database};Pooling=False")
                            connection.Open()
                            use command = connection.CreateCommand()

                            command.CommandText <-
                                "PRAGMA ignore_check_constraints = ON; UPDATE metadata SET format_version = 11; PRAGMA wal_checkpoint(TRUNCATE);"

                            command.ExecuteNonQuery() |> ignore

                        Expect.equal Schema.formatVersion 12 "current format"
                        Expect.isError (Store.openDirectory directory) "format 11 is not readable")
                testCase "approval statuses persist as their keys and round trip"
                <| fun () ->
                    for status in
                        [ ApprovalStatus.Reviewing
                          ApprovalStatus.AwaitingUser
                          ApprovalStatus.Approved
                          ApprovalStatus.Denied
                          ApprovalStatus.Failed
                          ApprovalStatus.Cancelled ] do
                        let approval =
                            { reviewer = "model"
                              status = status
                              rationale = "r"
                              position = 1L }

                        let text = Serialization.encode approval |> Utf8.decode
                        Expect.stringContains text $"\"status\":\"{ApprovalStatus.key status}\"" "stored key"
                        Expect.equal (roundTrip approval) approval "round trip"
                        Expect.equal (ApprovalStatus.ofKey (ApprovalStatus.key status)) status "key round trip"

                    Expect.isNone (ApprovalStatus.tryOfKey "trust-me") "unknown key rejected"

                    Expect.throws
                        (fun () ->
                            decode<ToolApproval>
                                """{"reviewer":"model","status":"trust-me","rationale":"","position":1}"""
                            |> ignore)
                        "unknown stored status rejected" ] ]
