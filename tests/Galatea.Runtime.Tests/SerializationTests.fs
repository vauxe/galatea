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
              [ testCase "domain values restore through their validated constructors"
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
                                      outcome = CallOutcome.Returned(InvocationOutput.Tool(ToolOutput.Content None)) } }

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
              [ testCase "store format mismatch with unchanged SQL is rejected before any store mutation"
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
                                "PRAGMA ignore_check_constraints = ON; UPDATE metadata SET format_version = 2; PRAGMA wal_checkpoint(TRUNCATE);"

                            command.ExecuteNonQuery() |> ignore

                        let before = File.ReadAllBytes database

                        match Store.openDirectory directory with
                        | Ok store ->
                            (store :> IDisposable).Dispose()
                            failtest "incompatible store format was accepted"
                        | Error detail -> Expect.stringContains detail "Store format" "explicit compatibility failure"

                        Expect.equal (File.ReadAllBytes database) before "incompatible store remains unchanged") ] ]
