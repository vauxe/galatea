module Galatea.App.ClientTransportTests

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.FSharp.Reflection
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Tui
open Galatea.App.Backend
open Galatea.App.Transport

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private temporary action =
    task {
        let root = TestPaths.temporaryPath "galatea-clients-"

        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            Directory.Delete(root, true)
    }

/// A stored model turn reads as `reply`, the event these tests wait for.
let private kind (item: JsonElement) =
    match ClientJson.assistantReply item with
    | Some _ -> "reply"
    | None -> item.GetProperty("kind").GetString() |> nonNull

let private requestId = ClientJson.notificationId

let private connect directory =
    Fixtures.connectSocket (Fixtures.sharedSocketPath directory) CancellationToken.None

let private send (stream: Stream) text =
    task {
        do! stream.WriteAsync(ReadOnlyMemory(Encoding.UTF8.GetBytes(text + "\n")))
        return stream.Flush()
    }

let private receive (reader: BoundedLineReader) until =
    task {
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
        let items = ResizeArray<JsonElement>()

        while not (until (Seq.toList items)) do
            let! awaited8 = reader.Read(timeout.Token)

            let line =
                awaited8 |> Option.defaultWith (fun () -> failtest "connection ended") |> ok

            use document = JsonDocument.Parse line
            items.Add(document.RootElement.Clone())

        return Seq.toList items
    }

let private saw kindValue items =
    items |> List.exists (fun item -> kind item = kindValue)

let private query id items =
    items
    |> List.exists (fun item -> kind item = "sessions" && requestId item = Some id)

let private waitBackend (server: Task<Result<unit, string>>) path =
    task {
        let timer = Stopwatch.StartNew()

        while not (Fixtures.hasSharedHost path)
              && not server.IsCompleted
              && timer.Elapsed < TimeSpan.FromSeconds 5. do
            do! System.Threading.Tasks.Task.Delay(5)

        if server.IsCompleted then
            let! awaited9 = server
            awaited9 |> ok

        return Expect.isTrue (Fixtures.hasSharedHost path) "server became available"
    }

let tests =
    testList
        "client transports"
        [
            testList
                "unit"
                [
                    testCase "protocol validates identity and fields"
                    <| fun () ->
                        Expect.equal
                            (Protocol.decode 1024 "{\"kind\":\"message\",\"id\":\"a\",\"id\":\"b\"}")
                            (Error
                                {
                                    id = None
                                    session = None
                                    code = ProblemCode.InvalidRequest
                                    text = "$.id is repeated"
                                })
                            "duplicate properties are rejected"

                        let missing = Protocol.decode 1024 "{\"kind\":\"message\",\"id\":\"a\"}"

                        match missing with
                        | Error problem ->
                            Expect.equal problem.id (Some "a") "valid request id correlates the error"
                            Expect.equal problem.text "$.text is required" "the missing member is named by path"
                        | _ -> failtest "Missing fields were accepted"

                        Expect.equal
                            (Protocol.decode 1024 "{\"kind\":\"sessions\",\"id\":\"a\",\"extra\":0}")
                            (Error
                                {
                                    id = Some "a"
                                    session = None
                                    code = ProblemCode.InvalidRequest
                                    text = "$.extra is not a known field"
                                })
                            "unknown fields are rejected"
                    testCaseTask "escaped 1000-model discovery fits one transport frame and decodes intact"
                    <| fun () ->
                        task {
                            let levels = [ for i in 0..15 -> string<int> i + String('<', 62) ]

                            let models =
                                [
                                    for i in 1..1000 ->
                                        {
                                            slug = string<int> i + String('>', 250)
                                            display_name = String('&', 512)
                                            reasoning_levels = Some levels
                                            context_window = None
                                            default_reasoning_level = Some levels.Head
                                        }
                                ]

                            let bounded = AvailableModel.bounded models
                            Expect.isNonEmpty bounded "first entry fits"
                            Expect.isLessThan bounded.Length models.Length "byte bound takes effect before count"

                            let note =
                                Notification.AvailableModels(
                                    "request",
                                    {
                                        provider = Some "openai"
                                        models = bounded
                                    }
                                )

                            let line = NotificationLine.encode note
                            let bytes = Encoding.UTF8.GetBytes(line + "\n")
                            Expect.isLessThan bytes.Length 1_048_576 "framed byte count"
                            use stream = new MemoryStream(bytes)
                            let reader = BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)
                            let! received = reader.Read CancellationToken.None

                            let decoded =
                                received.Value
                                |> Result.bind (ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes)

                            Expect.equal decoded (Ok note) "transport preserves the bounded reply"
                        }
                    testCaseTask "buffered invalid frames leave the next line intact"
                    <| fun () ->
                        task {
                            use input =
                                new MemoryStream(
                                    [|
                                        yield! Encoding.UTF8.GetBytes "123456\nok\n"
                                        yield 255uy
                                        yield 10uy
                                        yield! Encoding.UTF8.GetBytes "last"
                                    |]
                                )

                            let reader = BoundedLineReader(input, 4)

                            let read () =
                                task { return! reader.Read(CancellationToken.None) }

                            let! awaited11 = read ()
                            Expect.isError (awaited11 |> Option.get) "oversized frame is rejected"
                            let! awaited12 = read ()
                            Expect.equal (awaited12) (Some(Ok "ok")) "next frame remains intact"
                            let! awaited13 = read ()
                            Expect.isError (awaited13 |> Option.get) "invalid UTF-8 is rejected"
                            let! awaited14 = read ()
                            Expect.equal (awaited14) (Some(Ok "last")) "EOF completes a final frame"
                            let! awaited15 = read ()
                            Expect.isNone (awaited15) "EOF is stable"
                        }
                    testCase "record identities keep their wire shape and reject empty values"
                    <| fun () ->
                        let identity = RecordId.create "native:opaque:尾"
                        let encoded = JsonSerializer.Serialize identity
                        use wire = JsonDocument.Parse encoded
                        Expect.equal (wire.RootElement.GetString()) identity.value "identity remains a JSON string"

                        Expect.equal
                            (JsonSerializer.Deserialize(encoded, typeof<RecordId>) |> unbox<RecordId>)
                            identity
                            "opaque material survives"

                        for view in
                            [
                                HistoryReadView.InputDraft identity
                                HistoryReadView.RecordText(
                                    identity,
                                    RecordField.Text,
                                    { offset = 0L; maximumBytes = 32 }
                                )
                                HistoryReadView.Conversation
                                    { ConversationQuery.empty with
                                        around = Some identity
                                    }
                            ] do
                            let request = Request.ReadHistory("read", { session = "main"; view = view })

                            Expect.equal
                                (Protocol.decode 4096 (ClientProtocol.encode request) |> ok)
                                request
                                "typed requests preserve their source"

                        for value in [ ""; "   " ] do
                            Expect.isError (RecordId.tryCreate value) "empty identity is invalid"

                            Expect.throwsT<ArgumentException>
                                (fun () -> RecordId.create value |> ignore)
                                "an empty held identity is a bug"

                            let packet =
                                JsonSerializer.Serialize
                                    {|
                                        kind = "history"
                                        id = "read"
                                        session_id = "main"
                                        view = "record_text"
                                        record = value
                                    |}

                            Expect.isError (Protocol.decode 4096 packet) "invalid source cannot enter backend handling"

                    testCase "tool entries require a source and an explicit selection"
                    <| fun () ->
                        for selected in [ true; false ] do
                            let entry: CapabilityEntry =
                                {
                                    name = "name"
                                    description = "Description"
                                    description_truncated = None
                                    source = "MCP: test"
                                    selected = selected
                                }

                            let page =
                                { QueryResponseFixtures.capabilities "main" with
                                    entries = [ entry ]
                                }

                            let json = HostJson.serializeToElement page

                            Expect.equal
                                ((json.GetProperty("entries")[0]).GetProperty("selected").GetBoolean())
                                selected
                                "wire uses a boolean"

                            Expect.equal
                                (HostJson.decode<CapabilityPage> json |> ok)
                                page
                                "tool entry survives decoding"

                        let decodeEntries entries =
                            use json =
                                JsonDocument.Parse("""{"session_id":"main","entries":[""" + entries + "]}")

                            HostJson.decode<CapabilityPage> json.RootElement

                        for entry in
                            [
                                """{"name":"name","description":"Description","source":"Galatea"}"""
                                """{"name":"name","description":"Description","selected":true}"""
                                """{"name":"name","description":"Description","source":"Galatea","selected":null}"""
                                """{"name":"name","description":"Description","source":"Galatea","selected":true,"kind":"tool"}"""
                                """{"name":"name","description":"Description","source":"Galatea","selected":true,"id":"tool:name"}"""
                            ] do
                            Expect.isError (decodeEntries entry) "rejects the invalid tool entry"

                    testCase "history part selectors round trip and reject invalid fields"
                    <| fun () ->
                        for field in
                            [
                                RecordField.Text
                                RecordField.Reasoning
                                RecordField.Arguments
                                RecordField.Part 0
                                RecordField.Part 27
                            ] do
                            let request =
                                Request.ReadHistory(
                                    "read",
                                    {
                                        session = "main"
                                        view =
                                            HistoryReadView.RecordText(
                                                RecordId.create "record",
                                                field,
                                                { offset = 0L; maximumBytes = 128 }
                                            )
                                    }
                                )

                            let wire = ClientProtocol.encode request
                            use json = JsonDocument.Parse wire

                            Expect.equal
                                (json.RootElement.GetProperty("field").GetString())
                                field.key
                                "stable selector encoding"

                            Expect.equal (Protocol.decode 4096 wire |> ok) request "selector identity survives decoding"

                        for field in [ "output"; "part:-1"; "part:no"; "unknown" ] do
                            let wire =
                                JsonSerializer.Serialize
                                    {|
                                        kind = "history"
                                        id = "read"
                                        session_id = "main"
                                        view = "record_text"
                                        record = "record"
                                        field = field
                                    |}

                            Expect.isError (Protocol.decode 4096 wire) "invalid selector rejected at boundary"

                    testCase "result replacement has no wire control"
                    <| fun () ->
                        let raw =
                            """{"kind":"control","id":"old-resolution","session":"main","control":"resolve","call":"call_old","resolution":"returned","text":"claimed success"}"""

                        Expect.isError (Protocol.decode 4096 raw) "original uncertainty cannot be overwritten"
                    testCase "history read contracts retain large offsets and reject malformed ranges"
                    <| fun () ->
                        let wire =
                            """{"kind":"history","id":"read","view":"record_text","session_id":"session","record":"item","field":"text","offset":4294967296,"maximum_bytes":4096}"""

                        let decoded = Protocol.decode 4096 wire |> ok

                        match decoded with
                        | Request.ReadHistory(_,
                                              {
                                                  session = session
                                                  view = HistoryReadView.RecordText(record, field, range)
                                              }) ->
                            Expect.equal
                                (session, record.value, field, range.offset, range.maximumBytes)
                                ("session", "item", RecordField.Text, 4294967296L, 4096)
                                "typed values preserve the request"
                        | _ -> failtest "expected a typed history read"

                        Expect.equal
                            (Protocol.decode 4096 (ClientProtocol.encode decoded) |> ok)
                            decoded
                            "wire round trip retains the contract"

                        for invalid in [ "-1"; "1.5"; "\"0\""; "null" ] do
                            Expect.isError
                                (Protocol.decode 4096 (wire.Replace("4294967296", invalid)))
                                "invalid offsets fail at the protocol boundary"

                        Expect.isError
                            (Protocol.decode 4096 (wire.Replace("4096}", "16385}")))
                            "oversized read rejected"

                    testCase "history requests use typed views and reject the removed recall operation"
                    <| fun () ->
                        let query: HistoryRead =
                            {
                                session = "session-id"
                                view =
                                    HistoryReadView.Conversation
                                        {
                                            query = Some "中文"
                                            around = None
                                            cursor = None
                                            after = Some 9L
                                            pageSize = 8
                                        }
                            }

                        let request = Request.ReadHistory("current", query)
                        let wire = ClientProtocol.encode request
                        Expect.equal (Protocol.decode 4096 wire |> ok) request "typed query round trips"

                        for invalid in
                            [
                                """{"kind":"recall","id":"old","session":"main"}"""
                                """{"kind":"history","id":"old","session_id":"s"}"""
                                """{"kind":"history","id":"old","session_id":"s","view":"conversation","max_bytes":12}"""
                                """{"kind":"history","id":"old","session_id":"s","view":"conversation","record":"m"}"""
                                """{"kind":"history","id":"old","session_id":"s","view":"conversation","page_size":33}"""
                                """{"kind":"history","id":"old","session_id":"s","session":"main","view":"conversation"}"""
                            ] do
                            match Protocol.decode 4096 invalid with
                            | Error error -> Expect.equal error.id (Some "old") "rejection retains request identity"
                            | Ok _ -> failtest "Removed or malformed history request was accepted."

                    testCase "provider kinds round trip and share the protocol key set"
                    <| fun () ->
                        let cases target =
                            FSharpType.GetUnionCases target
                            |> Array.map (fun case -> FSharpValue.MakeUnion(case, [||]) |> nonNull)

                        let providerKeys =
                            cases typeof<Galatea.App.Common.ProviderKind>
                            |> Array.map (fun value ->
                                let kind = value :?> Galatea.App.Common.ProviderKind

                                Expect.equal
                                    (Galatea.App.Common.ProviderKind.tryParse kind.key)
                                    (Ok kind)
                                    $"provider kind {kind.key} round trips"

                                kind.key)
                            |> Set.ofArray

                        let protocolKeys =
                            cases typeof<Galatea.App.Common.ProviderKind>
                            |> Array.map (fun value -> (value :?> Galatea.App.Common.ProviderKind).key)
                            |> Set.ofArray

                        Expect.equal providerKeys protocolKeys "the provider and protocol unions expose the same keys"

                    testCase "provider kind failures agree across parser configuration editor and wire"
                    <| fun () ->
                        for value in [ "unknown"; "STUB" ] do
                            let error = "Unknown model dialect."

                            Expect.equal
                                (Galatea.App.Common.ProviderKind.tryParse value)
                                (Error error)
                                "provider parser returns a refusal"

                            Expect.equal
                                (Galatea.App.Common.ProviderKind.tryParse value)
                                (Error error)
                                "protocol parser returns a refusal"

                            Expect.equal
                                (Config.parse (
                                    JsonSerializer.Serialize
                                        {|
                                            providers = Map.ofList [ "custom", {| kind = value |} ]
                                        |}
                                 )
                                 |> Result.map ignore)
                                (Error "$.providers.custom.kind must be a known model dialect.")
                                "configuration names the invalid dialect"

                    testCase "fixed operations decode to the same types used by handlers"
                    <| fun () ->
                        for kind, field in [ "settings", "operation"; "control", "control" ] do
                            for value in [ "\"unknown\""; "null"; "7" ] do
                                let wire = sprintf "{\"id\":\"invalid\",\"kind\":\"%s\",\"%s\":%s}" kind field value

                                match Protocol.decode 4096 wire with
                                | Error error ->
                                    Expect.equal
                                        error.id
                                        (Some "invalid")
                                        "operation errors retain their request identity"
                                | Ok _ -> failtest "Invalid operation was accepted."

                    testCase "workspace decoding rejects ambiguous targets and invalid operation fields"
                    <| fun () ->
                        let directory = JsonSerializer.Serialize(Path.GetFullPath ".")

                        let prefix operation =
                            "{\"kind\":\"workspace\",\"id\":\"invalid\",\"operation\":\""
                            + operation
                            + "\","

                        let target = "\"workdir\":" + directory

                        let invalid =
                            [
                                prefix "list" + "\"path\":\".\"}"
                                prefix "list" + target + ",\"session_id\":\"s\"}"
                                prefix "list" + "\"workdir\":\"relative\"}"
                                prefix "list" + target + ",\"page_size\":129}"
                                prefix "list" + target + ",\"cursor\":7}"
                                prefix "search" + target + ",\"mode\":\"unknown\"}"
                                prefix "preview" + target + ",\"line\":1,\"offset\":0}"
                                prefix "preview" + target + ",\"offset\":-1}"
                                prefix "preview" + target + ",\"maximum_bytes\":0}"
                                prefix "git_diff" + target + ",\"offset\":1}"
                                prefix "mkdir" + target + ",\"query\":\"unused\"}"
                                prefix "capture" + target + ",\"path\":\"a\",\"text\":\"b\"}"
                                prefix "capture"
                                + target
                                + ",\"text\":\"b\",\"source\":{\"kind\":\"text\",\"id\":\"x\",\"id\":\"y\"}}"
                                prefix "capture"
                                + target
                                + ",\"text\":\"b\",\"source\":{\"kind\":\"diff\",\"id\":\"x\"}}"
                            ]

                        Expect.isError
                            (Protocol.decode 4096 (prefix "list" + target + ",\"path\":\"a\",\"path\":\"b\"}"))
                            "duplicate envelope fields are refused before trusting identity"

                        for wire in invalid do
                            match Protocol.decode 4096 wire with
                            | Error error -> Expect.equal error.id (Some "invalid") "failure retains request identity"
                            | Ok _ -> failtestf "Malformed request accepted: %s" wire

                    testCase "the obsolete goal control is unsupported"
                    <| fun () ->
                        let wire = """{"kind":"control","id":"goal","control":"goal","session":"main"}"""

                        match Protocol.decode 4096 wire with
                        | Error problem ->
                            Expect.equal problem.id (Some "goal") "the rejection identifies the request"

                            Expect.equal
                                problem.code
                                ProblemCode.InvalidRequest
                                "unsupported control operations are invalid"

                            Expect.stringStarts
                                problem.text
                                "$.control must be one of: "
                                "the control tag is unsupported"
                        | Ok _ -> failtest "The obsolete goal control was accepted"

                    testCase "active controls reject unknown fields"
                    <| fun () ->
                        let wire =
                            """{"kind":"control","id":"cancel","control":"cancel","session":"main","extra":0}"""

                        match Protocol.decode 4096 wire with
                        | Error problem ->
                            Expect.equal
                                problem.text
                                "$.extra is not a known field"
                                "the control rejects the extra field"
                        | Ok _ -> failtest "The active control accepted an unknown field"

                    testCase "wire requests reject duplicate headers and unsupported fields"
                    <| fun () ->
                        let directory =
                            JsonSerializer.Serialize(Galatea.App.TestPaths.absolutePath "/project")

                        for field in [ "kind"; "id"; "operation"; "control"; "path" ] do
                            let wire =
                                "{\"kind\":\"workspace\",\"id\":\"request\",\"operation\":\"preview\",\"workdir\":"
                                + directory
                                + ",\"path\":\"file\",\""
                                + field
                                + "\":\"unexpected\"}"

                            Expect.isError
                                (Protocol.decode 4096 wire)
                                "invalid wire fields are rejected at the boundary"

                    testCase "message targets and first binding survive client codec round-trip"
                    <| fun () ->
                        let raw =
                            """{"kind":"message","id":"one","session_id":"session-123","text":"context","context_only":true}"""

                        let request = Protocol.decode 1_048_576 raw |> ok
                        let again = ClientProtocol.encode request |> Protocol.decode 1_048_576 |> ok

                        match again with
                        | Request.Message message ->
                            Expect.equal (Message.selector message) None "no selector is inferred from a Session ID"
                            Expect.equal (Message.sessionId message) (Some "session-123") "explicit target survives"
                            Expect.isTrue message.context_only "context-only flag survives"
                        | _ -> failtest "expected message"

                        Expect.isError
                            (Protocol.decode
                                1_048_576
                                """{"kind":"message","id":"two","session":"root","session_id":"child","text":"x"}""")
                            "mutually exclusive targets are enforced"

                    testCase "host instance and launch mode are explicit and strictly decoded"
                    <| fun () ->
                        for mode in [ HostMode.Standalone; HostMode.Shared ] do
                            let value =
                                Notification.Host
                                    {
                                        instance = "host-instance"
                                        mode = mode
                                    }

                            let decoded = Protocol.encode value |> ClientProtocol.decode 4096 |> ok
                            Expect.equal decoded value "the transport preserves ownership mode"
                            Expect.isNone (Response.requestId decoded) "host metadata cannot acknowledge a request"

                        for raw in
                            [
                                """{"kind":"host","host":{"instance":"a"}}"""
                                """{"kind":"host","host":{"mode":{"kind":"shared"}}}"""
                                """{"kind":"host","host":{"instance":"a","mode":{"kind":"other"}}}"""
                                """{"kind":"host","host":{"instance":1,"mode":{"kind":"shared"}}}"""
                                """{"kind":"host","host":{"instance":"a","mode":false}}"""
                                """{"kind":"host","host":{"instance":"a","mode":{"kind":"shared"},"mode":{"kind":"standalone"}}}"""
                                """{"kind":"host","host":{"instance":"a","mode":{"kind":"shared"},"extra":true}}"""
                            ] do
                            Expect.isError (ClientProtocol.decode 4096 raw) "rejects invalid host metadata"

                    testCase "subscription, status, and deletion use strict correlated wire objects"
                    <| fun () ->
                        let maximum = ClientLimits.maxObjectUtf8Bytes
                        let decode line = Protocol.decode maximum line
                        let notification line = ClientProtocol.decode maximum line

                        let requests =
                            [
                                Request.Subscribe("s", Some "new-root")
                                Request.Subscribe("u", None)
                                Request.HostStatus "h"
                                Request.DeleteSession("d", "root", false)
                                Request.DeleteSession("f", "root", true)
                            ]

                        for request in requests do
                            Expect.equal (decode (ClientProtocol.encode request)) (Ok request) "request round trip"

                        for line in
                            [
                                """{"kind":"subscribe","id":"u"}"""
                                """{"kind":"subscribe","id":"u","session_id":null}"""
                            ] do
                            Expect.equal (decode line) (Ok(Request.Subscribe("u", None))) "absent or null unsubscribes"

                        Expect.equal
                            (decode """{"kind":"delete_session","id":"d","session_id":"root"}""")
                            (Ok(Request.DeleteSession("d", "root", false)))
                            "force defaults to false"

                        for invalid in
                            [
                                """{"kind":"subscribe","id":"bad","session_id":" "}"""
                                """{"kind":"subscribe","id":"bad","session_id":1}"""
                                """{"kind":"subscribe","id":"bad","session_id":null,"session_id":"root"}"""
                                """{"kind":"host_status","id":"bad","unknown":false}"""
                                """{"kind":"delete_session","id":"bad","force":true}"""
                                """{"kind":"delete_session","id":"bad","session_id":"root","force":null}"""
                                """{"kind":"delete_session","id":"bad","session_id":"root","force":"true"}"""
                            ] do
                            match decode invalid with
                            | Error problem ->
                                Expect.equal problem.id (Some "bad") "invalid requests retain their ID"
                                Expect.equal problem.code ProblemCode.InvalidRequest "strict failure"
                            | Ok request -> failtestf "Unexpected valid request: %A" request

                        let status =
                            {
                                instance = "instance"
                                pid = 321
                                uptime_ms = 1000L
                                connected_clients = 2
                                db_bytes = 500L
                                wal_bytes = 300L
                                sessions_dir_bytes = 10L
                                leaf_tasks_running = 1
                                leaf_tasks_pending = 2
                                leaf_tasks_limit = 3
                                sessions =
                                    [
                                        {
                                            session = "child"
                                            selector = "child"
                                            parent = Some "root"
                                            title = None
                                            workdir = "/work"
                                            model = "model"
                                            state = SessionRunState.Running
                                            stepping = true
                                            turn_steps = 3
                                            consecutive_tool_failures = 2
                                            tokens_charged = 50L
                                            budget_limit = Some 100L
                                            last_activity = 42L
                                            tasks =
                                                [
                                                    {
                                                        task_id = "task"
                                                        name = "probe"
                                                        state = HostTaskState.Running
                                                        elapsed_ms = Some 50L
                                                    }
                                                ]
                                        }
                                    ]
                            }

                        let replies =
                            [
                                Notification.Subscribed("s", Some "canonical")
                                Notification.Subscribed("u", None)
                                Notification.HostStatus("h", status)
                                Notification.Deleted("d", "canonical", 2)
                                Notification.Deleted("f", "canonical", 3)
                            ]

                        for request, reply in List.zip requests replies do
                            Expect.equal (notification (Protocol.encode reply)) (Ok reply) "response round trip"
                            Expect.isTrue (Response.matches request reply) "correlated response"

                        use subscribed = JsonDocument.Parse(Protocol.encode replies.Head)

                        Expect.equal
                            (subscribed.RootElement.GetProperty("session_id").GetString())
                            "canonical"
                            "canonical wire ID"

                        Expect.isFalse
                            (Response.matches requests[0] replies[1])
                            "another subscription acknowledgement cannot settle this request"

                        for invalid in
                            [
                                """{"kind":"subscribed","id":"bad","session_id":null}"""
                                """{"kind":"subscribed","id":"bad","session":"root"}"""
                                """{"kind":"host_status","id":"bad","status":{"pid":321}}"""
                                """{"kind":"deleted","id":"bad","session_id":"root","deleted_count":"2"}"""
                                """{"kind":"deleted","id":"bad","session_id":"root","deleted_count":2,"extra":0}"""
                            ] do
                            match notification invalid with
                            | Ok(Notification.Problem problem) ->
                                Expect.equal problem.id (Some "bad") "invalid responses retain their ID"
                                Expect.equal problem.code ProblemCode.InvalidRequest "strict failure"
                            | other -> failtestf "Expected invalid response, got %A" other

                    testCase "quit agent is a strict host request with a correlated shutdown receipt"
                    <| fun () ->
                        let request = Request.QuitAgent "stop-host"

                        Expect.equal
                            (ClientProtocol.encode request |> Protocol.decode 4096 |> ok)
                            request
                            "typed host action"

                        let notification = Notification.Quitting "stop-host"

                        Expect.equal
                            (Protocol.encode notification |> ClientProtocol.decode 4096 |> ok)
                            notification
                            "typed receipt"

                        Expect.isTrue (Response.matches request notification) "matching request is acknowledged"

                        Expect.isFalse
                            (Response.matches (Request.QuitAgent "other") notification)
                            "other request stays unresolved"

                        for raw in
                            [
                                """{"kind":"quit_agent","id":"x","session_id":"s"}"""
                                """{"kind":"quit_agent","id":""}"""
                                """{"kind":"quit_agent","id":"x","id":"y"}"""
                            ] do
                            Expect.isError
                                (Protocol.decode 4096 raw)
                                "host action has no Session target or ambiguous identity"

                        Expect.isError
                            (ClientProtocol.decode 4096 """{"kind":"quitting","id":"x","complete":true}""")
                            "receipt never claims completed cleanup"

                    testCase "typed query notifications cross the client codec"
                    <| fun () ->
                        let entry: Galatea.Protocol.SessionListEntry =
                            {
                                snapshot = QueryResponseFixtures.snapshot "s"
                                activity = "Idle"
                                priority = 2L
                                last_activity = 0L
                            }

                        for value in
                            [
                                Notification.Sessions(
                                    "query-id",
                                    {
                                        entries = [ entry ]
                                        cursor = Some "next"
                                    }
                                )
                                Notification.Session
                                    { entry.snapshot with
                                        context =
                                            {
                                                estimated_tokens = None
                                                window_tokens = 0L
                                            }
                                    }
                                Notification.Capabilities("query-id", QueryResponseFixtures.capabilities "s")
                                Notification.Renamed("query-id", "s")
                            ] do
                            Expect.equal
                                (Protocol.encode value |> ClientProtocol.decode 1_048_576 |> ok)
                                value
                                "typed result survives transport"

                    testCase "malformed query replies retain the request identity"
                    <| fun () ->
                        let entry: Galatea.Protocol.SessionListEntry =
                            {
                                snapshot = QueryResponseFixtures.snapshot "s"
                                activity = "Idle"
                                priority = 2L
                                last_activity = 0L
                            }

                        let page entries =
                            (HostJson.serialize ({ entries = entries; cursor = None }: SessionPage))

                        let payload = page [ entry ]

                        for kind, body in
                            [
                                "sessions", payload.Replace("\"stepping\":false,", "")
                                "sessions", payload.Replace("\"root\":\"s\",", "")
                                "sessions", payload.Replace("\"window_tokens\":1000", "\"window_tokens\":null")
                                "sessions", "{\"entries\":null}"
                                "settings", "{\"entries\":[]}"
                                "capabilities", "{\"entries\":null}"
                            ] do
                            let wire =
                                "{\"kind\":\"" + kind + "\",\"id\":\"request-id\",\"items\":" + body + "}"

                            match ClientProtocol.decode 1_048_576 wire |> ok with
                            | Notification.Problem problem ->
                                Expect.equal problem.id (Some "request-id") "invalid payload remains correlated"
                            | reply -> failtestf "malformed %s response accepted: %A" kind reply

                    testCase "rename receipts match a root selector by request ID"
                    <| fun () ->
                        let request = Request.Rename("rename", { session_id = "main"; title = "Title" })

                        Expect.isFalse
                            (Response.matches request (Notification.Renamed("other", "session-id")))
                            "another request cannot acknowledge this rename"

                        Expect.isTrue
                            (Response.matches request (Notification.Renamed("rename", "session-id")))
                            "the receipt carries the canonical Session ID"

                    testCase "answer receipts match the question when the request uses a root selector"
                    <| fun () ->
                        let request = Request.Answer("answer", "main", "turn/question", "Yes")

                        Expect.isTrue
                            (Response.matches
                                request
                                (Notification.Accepted("answer", "session-id", "turn/question", 1L)))
                            "the receipt carries the canonical Session ID and the answered question"

                        Expect.isFalse
                            (Response.matches request (Notification.Accepted("answer", "main", "turn/other", 1L)))
                            "a receipt for another question cannot acknowledge the answer"

                        Expect.isFalse
                            (Response.matches
                                request
                                (Notification.Accepted("other", "session-id", "turn/question", 1L)))
                            "another request cannot acknowledge this answer"

                    testCase "obsolete initialization messages are rejected"
                    <| fun () ->
                        Expect.isError
                            (Protocol.decode 4096 """{"kind":"initialize","id":"old","workdir":"/tmp"}""")
                            "initialization is no longer an action"

                        Expect.isError
                            (ClientProtocol.decode 4096 """{"kind":"ready","id":"old","items":[]}""")
                            "readiness uses a read-only query"

                    testCaseTask "an oversized query returns a correlated problem within the client line limit"
                    <| fun () ->
                        task {
                            use output = new StringWriter()
                            use writer = new ClientOutput(output, 2_000_000L, ignore, CancellationToken.None)
                            let payload = String.replicate 1_100_000 "x"
                            writer.Send(NotificationLine.encode (Notification.Renamed("large-query", payload)))
                            do! writer.Complete()
                            let line = output.ToString().Trim()

                            Expect.isLessThan
                                (Encoding.UTF8.GetByteCount line)
                                1_048_576
                                "fallback fits the client decoder"

                            match ClientProtocol.decode 1_048_576 line with
                            | Ok(Notification.Problem problem) ->
                                Expect.equal problem.id (Some "large-query") "the error remains correlated"
                            | other -> failtestf "expected a correlated output-size problem: %A" other
                        }

                    testCaseTask "a blocked writer cannot hold execution producers or grow its output queue"
                    <| fun () ->
                        task {
                            let entered =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let blocked =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            use output =
                                { new TextWriter() with
                                    member _.Encoding = Encoding.UTF8

                                    member _.WriteLineAsync(_: ReadOnlyMemory<char>, cancellation: CancellationToken) =
                                        entered.TrySetResult() |> ignore
                                        blocked.Task.WaitAsync(cancellation)
                                }

                            let mutable closed = 0

                            use writer =
                                new ClientOutput(
                                    output,
                                    1024L,
                                    (fun () -> Interlocked.Increment(&closed) |> ignore),
                                    CancellationToken.None
                                )

                            let notification =
                                Notification.Problem
                                    {
                                        id = None
                                        session = None
                                        code = ProblemCode.Refused
                                        text = String.replicate 700 "x"
                                    }

                            writer.Send(NotificationLine.encode notification)
                            do! entered.Task.WaitAsync(TimeSpan.FromSeconds 2.)
                            writer.Send(NotificationLine.encode notification)
                            Expect.equal closed 1 "in-flight bytes count against the bounded queue"

                            Expect.isTrue
                                writer.Cancellation.IsCancellationRequested
                                "blocked connection is disconnected"

                            do! writer.Complete().WaitAsync(TimeSpan.FromSeconds 2.)
                        }
                ]
            testList
                "integration"
                [
                    testCaseTask "exact sessions query reads archived metadata without creating work"
                    <| fun () ->
                        task {
                            do!
                                temporary (fun root ->
                                    task {
                                        let directory = Path.Combine(root, "data")
                                        let path = directory
                                        use stop = new CancellationTokenSource()

                                        let server =
                                            AgentBackend.start
                                                Fixtures.services
                                                directory
                                                None
                                                ignore
                                                ignore
                                                stop.Token

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do! waitBackend server path
                                                        let! awaited23 = connect path
                                                        use stream = awaited23
                                                        let reader = BoundedLineReader(stream, 16_777_216)

                                                        let sendAndReceive id payload expectedKind =
                                                            task {
                                                                do! send stream payload

                                                                let! awaited25 =
                                                                    receive reader (fun items ->
                                                                        items
                                                                        |> List.exists (fun item ->
                                                                            kind item = expectedKind
                                                                            && requestId item = Some id))

                                                                return
                                                                    awaited25
                                                                    |> List.find (fun item ->
                                                                        kind item = expectedKind
                                                                        && requestId item = Some id)
                                                            }

                                                        let! admitted =
                                                            sendAndReceive
                                                                "seed"
                                                                ("{\"kind\":\"message\",\"id\":\"seed\",\"session\":\"archived\",\"text\":\"saved context\",\"context_only\":true,\"workdir\":"
                                                                 + JsonSerializer.Serialize(root)
                                                                 + "}")
                                                                "accepted"

                                                        let session = admitted.GetProperty("session").GetString()

                                                        let control id name extra =
                                                            task {
                                                                let! _ =
                                                                    sendAndReceive
                                                                        id
                                                                        ("{\"kind\":\"control\",\"id\":"
                                                                         + JsonSerializer.Serialize(id)
                                                                         + ",\"session\":"
                                                                         + JsonSerializer.Serialize(session)
                                                                         + ",\"control\":"
                                                                         + JsonSerializer.Serialize(name)
                                                                         + extra
                                                                         + "}")
                                                                        "accepted"

                                                                return ()
                                                            }

                                                        do! control "budget-archived" "budget" ",\"tokens\":1200"

                                                        do! control "close-archived" "close" ""

                                                        let lookup id includeEnded =
                                                            task {
                                                                let! awaited32 =
                                                                    sendAndReceive
                                                                        id
                                                                        ("{\"kind\":\"sessions\",\"id\":"
                                                                         + JsonSerializer.Serialize(id)
                                                                         + ",\"session_id\":"
                                                                         + JsonSerializer.Serialize(session)
                                                                         + ",\"include_ended\":"
                                                                         + (if includeEnded then "true" else "false")
                                                                         + "}")
                                                                        "sessions"

                                                                return
                                                                    awaited32 |> fun item -> item.GetProperty("items")
                                                            }

                                                        let! awaited33 = lookup "without-ended" false

                                                        Expect.equal
                                                            (awaited33.GetProperty("entries").GetArrayLength())
                                                            0
                                                            "default list visibility still excludes ended Sessions"

                                                        let! result = lookup "archived-metadata" true
                                                        let entries = result.GetProperty("entries")

                                                        Expect.equal
                                                            (entries.GetArrayLength())
                                                            1
                                                            "exact lookup returns one archived snapshot"

                                                        Expect.isFalse
                                                            (fst (result.TryGetProperty "cursor"))
                                                            "no extra page"

                                                        let snapshot = (entries[0]).GetProperty "snapshot"

                                                        Expect.equal
                                                            (snapshot.GetProperty("session").GetString())
                                                            session
                                                            "identity is exact"

                                                        Expect.equal
                                                            (snapshot.GetProperty("state").GetString())
                                                            "closed"
                                                            "closed state survives"

                                                        Expect.equal
                                                            (snapshot
                                                                .GetProperty("workspace")
                                                                .GetProperty("path")
                                                                .GetString())
                                                            root
                                                            "retained binding determines the directory"

                                                        Expect.equal
                                                            (snapshot.GetProperty("budget_limit").GetInt64())
                                                            1200L
                                                            "retained budget is available"

                                                        Expect.equal
                                                            (snapshot
                                                                .GetProperty("binding")
                                                                .GetProperty("tools")
                                                                .ValueKind)
                                                            JsonValueKind.Array
                                                            "retained tool binding is available"

                                                        // Session IDs are plain names; an unknown one is an empty, correlated result.
                                                        let! missing =
                                                            sendAndReceive
                                                                "missing-id"
                                                                "{\"kind\":\"sessions\",\"id\":\"missing-id\",\"session_id\":\"missing\",\"include_ended\":true}"
                                                                "sessions"

                                                        return
                                                            Expect.equal
                                                                (missing
                                                                    .GetProperty("items")
                                                                    .GetProperty("entries")
                                                                    .GetArrayLength())
                                                                0
                                                                "an unknown Session ID matches nothing"
                                                    })
                                                (fun () ->
                                                    task {
                                                        stop.Cancel()
                                                        let! awaited36 = server.WaitAsync(TimeSpan.FromSeconds 5.)
                                                        return awaited36 |> ok
                                                    }))
                                    })

                        }
                    testCaseTask "serve shares local Sessions but routes receipts and queries to their own connection"
                    <| fun () ->
                        task {
                            do!
                                temporary (fun root ->
                                    task {
                                        let directory = Path.Combine(root, "data")
                                        let path = directory
                                        use stop = new CancellationTokenSource()

                                        let server =
                                            AgentBackend.start
                                                Fixtures.services
                                                directory
                                                None
                                                ignore
                                                ignore
                                                stop.Token

                                        do!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do! waitBackend server path

                                                        Expect.equal
                                                            (File.GetUnixFileMode(Fixtures.sharedSocketPath path))
                                                            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                                            "the host socket is owner-only"

                                                        let message =
                                                            "{\"kind\":\"message\",\"id\":\"message-one\",\"session\":\"main\",\"text\":\"hello from A\",\"workdir\":"
                                                            + JsonSerializer.Serialize(root)
                                                            + "}"

                                                        let! accepted =
                                                            task {
                                                                let! awaited38 = connect path
                                                                use first = awaited38
                                                                let! awaited39 = connect path
                                                                use second = awaited39
                                                                let readerA = BoundedLineReader(first, 16_777_216)
                                                                let readerB = BoundedLineReader(second, 16_777_216)

                                                                do!
                                                                    send
                                                                        first
                                                                        """{"kind":"subscribe","id":"a-sub","session_id":"main"}"""

                                                                do!
                                                                    send
                                                                        second
                                                                        """{"kind":"subscribe","id":"b-sub","session_id":"main"}"""

                                                                let! _ =
                                                                    receive readerB (fun items ->
                                                                        items
                                                                        |> List.exists (fun item ->
                                                                            kind item = "subscribed"
                                                                            && requestId item = Some "b-sub"))

                                                                do! send first message

                                                                let! receivedA =
                                                                    receive readerA (fun items ->
                                                                        saw "accepted" items && saw "reply" items)

                                                                let accepted =
                                                                    receivedA
                                                                    |> List.find (fun item -> kind item = "accepted")

                                                                do!
                                                                    send
                                                                        second
                                                                        """{"kind":"sessions","id":"query-b"}"""


                                                                let! receivedB =
                                                                    receive readerB (fun items ->
                                                                        query "query-b" items && saw "reply" items)


                                                                Expect.isFalse
                                                                    (receivedB
                                                                     |> List.exists (fun item ->
                                                                         kind item = "accepted"))
                                                                    "A's receipt is private to A"

                                                                let _, effects =
                                                                    ClientState.create root "draft"
                                                                    |> (ClientTransition.update 0L) (
                                                                        ClientEvent.Act(
                                                                            ClientAction.OpenPanel PanelKind.Hub
                                                                        )
                                                                    )

                                                                let listing =
                                                                    effects
                                                                    |> List.pick (function
                                                                        | ClientEffect.Send(Request.Sessions _ as request) ->
                                                                            Some request
                                                                        | _ -> None)

                                                                let listingId = Request.id listing

                                                                do! send first (ClientProtocol.encode listing)


                                                                let! restA =
                                                                    receive readerA (fun items ->
                                                                        items
                                                                        |> List.exists (fun item ->
                                                                            requestId item = Some listingId))


                                                                let listed =
                                                                    restA
                                                                    |> List.find (fun item ->
                                                                        requestId item = Some listingId)

                                                                Expect.equal
                                                                    (kind listed)
                                                                    "sessions"
                                                                    "the actual TUI opening request is accepted by the backend"

                                                                Expect.equal
                                                                    (listed
                                                                        .GetProperty("items")
                                                                        .GetProperty("entries")
                                                                        .GetArrayLength())
                                                                    1
                                                                    "unfiltered TUI request returns the retained Session"

                                                                Expect.isFalse
                                                                    (restA
                                                                     |> List.exists (fun item ->
                                                                         requestId item = Some "query-b"))
                                                                    "B's query response is private to B"

                                                                Expect.equal
                                                                    (BackendDiscovery.claimSupervisor directory
                                                                     |> Result.map ignore)
                                                                    (Error BackendDiscovery.supervisorBusy)
                                                                    "the shared host holds the application lock"

                                                                return accepted
                                                            }


                                                        Expect.isFalse
                                                            server.IsCompleted
                                                            "disconnecting all clients does not stop serve"

                                                        let! awaited47 = connect path
                                                        use reopened = awaited47
                                                        let reader = BoundedLineReader(reopened, 16_777_216)

                                                        let! initial =
                                                            receive reader (fun items -> saw "session" items)

                                                        Expect.equal
                                                            ((initial |> List.find (fun item -> kind item = "session"))
                                                                .GetProperty("snapshot")
                                                                .GetProperty("selector")
                                                                .GetString())
                                                            "main"
                                                            "reconnect sends a saved Session snapshot"

                                                        do! send reopened message

                                                        do!
                                                            send
                                                                reopened
                                                                """{"kind":"sessions","id":"after-redelivery"}"""

                                                        let! repeated = receive reader (query "after-redelivery")

                                                        let receipt =
                                                            repeated |> List.find (fun item -> kind item = "accepted")

                                                        Expect.equal
                                                            (receipt.GetRawText())
                                                            (accepted.GetRawText())
                                                            "redelivery returns the same durable receipt"

                                                        return
                                                            Expect.isFalse
                                                                (repeated
                                                                 |> List.exists (fun item -> kind item = "reply"))
                                                                "reconnect does not rerun completed input"
                                                    })
                                                (fun () ->
                                                    task {
                                                        stop.Cancel()
                                                        let! awaited52 = server.WaitAsync(TimeSpan.FromSeconds 5.)
                                                        return awaited52 |> ok
                                                    }))

                                        return
                                            Expect.isFalse
                                                (Fixtures.hasSharedHost path)
                                                "normal shutdown removes its own discovery"
                                    })

                        }
                    testCaseTask "context-only admission waits for guidance and retained reply matches stream identity"
                    <| fun () ->
                        task {
                            do!
                                temporary (fun root ->
                                    task {
                                        let directory = Path.Combine(root, "data")
                                        let path = directory
                                        use stop = new CancellationTokenSource()

                                        let server =
                                            AgentBackend.start
                                                Fixtures.services
                                                directory
                                                None
                                                ignore
                                                ignore
                                                stop.Token

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do! waitBackend server path
                                                        let! awaited54 = connect path
                                                        use client = awaited54
                                                        let reader = BoundedLineReader(client, 16_777_216)

                                                        do!
                                                            send
                                                                client
                                                                """{"kind":"subscribe","id":"sub","session_id":"one"}"""

                                                        do!
                                                            send
                                                                client
                                                                (JsonSerializer.Serialize
                                                                    {|
                                                                        kind = "message"
                                                                        id = "context"
                                                                        session = "one"
                                                                        text = "shell output"
                                                                        context_only = true
                                                                        workdir = root
                                                                    |})

                                                        let! awaited56 = receive reader (saw "accepted")

                                                        let accepted =
                                                            awaited56
                                                            |> List.find (fun item -> kind item = "accepted")

                                                        let sessionId = accepted.GetProperty("session").GetString()

                                                        do! send client """{"kind":"sessions","id":"state"}"""

                                                        let! awaited58 = receive reader (query "state")

                                                        let states =
                                                            awaited58
                                                            |> List.find (fun item -> requestId item = Some "state")
                                                            |> fun item ->
                                                                item
                                                                    .GetProperty("items")
                                                                    .GetProperty("entries")
                                                                    .EnumerateArray()
                                                                |> Seq.map (fun entry -> entry.GetProperty "snapshot")
                                                                |> Seq.toList

                                                        let state =
                                                            states
                                                            |> List.find (fun item ->
                                                                item.GetProperty("session").GetString() = sessionId)
                                                            |> fun item -> item.GetProperty("state").GetString()

                                                        Expect.equal
                                                            state
                                                            "idle"
                                                            "context-only Input does not schedule a model turn"

                                                        do!
                                                            send
                                                                client
                                                                (JsonSerializer.Serialize
                                                                    {|
                                                                        kind = "message"
                                                                        id = "guidance"
                                                                        session_id = sessionId
                                                                        text = "hello"
                                                                    |})


                                                        let! events =
                                                            receive reader (fun items ->
                                                                saw "accepted" items && saw "reply" items)

                                                        let reply =
                                                            events |> List.find (fun item -> kind item = "reply")

                                                        let expected =
                                                            "stream:"
                                                            + reply
                                                                .GetProperty("message")
                                                                .GetProperty("parent")
                                                                .GetString()

                                                        do!
                                                            send
                                                                client
                                                                (JsonSerializer.Serialize
                                                                    {|
                                                                        kind = "history"
                                                                        id = "history"
                                                                        view = "conversation"
                                                                        session_id = sessionId
                                                                    |})


                                                        let! awaited62 =
                                                            receive reader (fun items ->
                                                                items
                                                                |> List.exists (fun item ->
                                                                    kind item = "history"
                                                                    && requestId item = Some "history"))

                                                        let history =
                                                            awaited62
                                                            |> List.find (fun item ->
                                                                kind item = "history"
                                                                && requestId item = Some "history")
                                                            |> fun item ->
                                                                match
                                                                    ClientProtocol.decode
                                                                        16_777_216
                                                                        (item.GetRawText())
                                                                with
                                                                | Ok(Notification.History(_,
                                                                                          HistoryReply.Conversation page)) ->
                                                                    Galatea.Tui.RecordProjection.items
                                                                        page.messages
                                                                        page.tasks
                                                                | other ->
                                                                    failtestf
                                                                        "expected a conversation page, got %A"
                                                                        other

                                                        Expect.isTrue
                                                            (history
                                                             |> List.exists (fun item -> item.kind = ItemKind.Context))
                                                            "captured shell output is retained as context"

                                                        Expect.isTrue
                                                            (history |> List.exists (fun item -> item.id = expected))
                                                            "assistant entry has the same ID as its live stream"

                                                        let user =
                                                            history
                                                            |> List.find (fun item -> item.kind = ItemKind.User)

                                                        return
                                                            Expect.equal
                                                                user.label
                                                                "You"
                                                                "local history matches live user labels"
                                                    })
                                                (fun () ->
                                                    task {
                                                        stop.Cancel()
                                                        let! awaited63 = server.WaitAsync(TimeSpan.FromSeconds 5.)
                                                        return awaited63 |> ok
                                                    }))
                                    })

                        }
                    testCaseTask "large conversation pages preserve every cursor item and offer exact text chunks"
                    <| fun () ->
                        task {
                            do!
                                temporary (fun root ->
                                    task {
                                        let directory = Path.Combine(root, "data")
                                        let discovery = directory
                                        use stop = new CancellationTokenSource()

                                        let server =
                                            AgentBackend.start
                                                Fixtures.services
                                                directory
                                                None
                                                ignore
                                                ignore
                                                stop.Token

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do! waitBackend server discovery
                                                        let! awaited65 = connect discovery
                                                        use client = awaited65
                                                        let reader = BoundedLineReader(client, 16_777_216)
                                                        let body = String.replicate 18_000 "界"

                                                        let message id target =
                                                            let fields =
                                                                match target with
                                                                | None ->
                                                                    [
                                                                        "session", JsonFixture.value "large"
                                                                        "workdir", JsonFixture.value root
                                                                    ]
                                                                | Some session ->
                                                                    [ "session_id", JsonFixture.value session ]

                                                            JsonFixture.objectValue (
                                                                [
                                                                    "kind", JsonFixture.value "message"
                                                                    "id", JsonFixture.value id
                                                                    "text", JsonFixture.value body
                                                                    "context_only", JsonFixture.boolean true
                                                                ]
                                                                @ fields
                                                            )
                                                            |> _.GetRawText()

                                                        do! send client (message "large-0" None)

                                                        let! awaited67 =
                                                            receive reader (fun items ->
                                                                items
                                                                |> List.exists (fun item ->
                                                                    kind item = "accepted"
                                                                    && requestId item = Some "large-0"))

                                                        let first =
                                                            awaited67
                                                            |> List.find (fun item ->
                                                                kind item = "accepted"
                                                                && requestId item = Some "large-0")

                                                        let session =
                                                            first.GetProperty("session").GetString()
                                                            |> Option.ofObj
                                                            |> Option.defaultValue ""

                                                        let firstInput =
                                                            first.GetProperty("input").GetString()
                                                            |> Option.ofObj
                                                            |> Option.defaultValue ""

                                                        for index in 1..15 do
                                                            do!
                                                                send
                                                                    client
                                                                    (message ("large-" + string index) (Some session))


                                                        let! awaited69 =
                                                            receive reader (fun items ->
                                                                items
                                                                |> List.filter (fun item ->
                                                                    kind item = "accepted"
                                                                    && requestId item
                                                                       |> Option.exists (
                                                                           _.StartsWith(
                                                                               "large-",
                                                                               StringComparison.Ordinal
                                                                           )
                                                                       ))
                                                                |> List.length
                                                                    =
                                                                    15)

                                                        awaited69 |> ignore
                                                        let seen = Collections.Generic.HashSet<string>()
                                                        let mutable cursor: string option = None
                                                        let mutable paging = true
                                                        let mutable pageNumber = 0

                                                        while paging do
                                                            pageNumber <- pageNumber + 1
                                                            let id = "page-" + string pageNumber

                                                            let fields =
                                                                [
                                                                    "kind", JsonFixture.value "history"
                                                                    "id", JsonFixture.value id
                                                                    "view", JsonFixture.value "conversation"
                                                                    "session_id", JsonFixture.value session
                                                                    "page_size", JsonFixture.integer 20L
                                                                ]
                                                                @ (cursor
                                                                   |> Option.map (fun value ->
                                                                       [ "cursor", JsonFixture.value value ])
                                                                   |> Option.defaultValue [])

                                                            do!
                                                                send
                                                                    client
                                                                    (JsonFixture.objectValue fields |> _.GetRawText())


                                                            let! awaited71 =
                                                                receive reader (fun items ->
                                                                    items
                                                                    |> List.exists (fun item ->
                                                                        kind item = "history"
                                                                        && requestId item = Some id))

                                                            let reply =
                                                                awaited71
                                                                |> List.find (fun item ->
                                                                    kind item = "history" && requestId item = Some id)

                                                            Expect.isLessThan
                                                                (Encoding.UTF8.GetByteCount(reply.GetRawText()))
                                                                1_048_576
                                                                "notification fits client line limit"

                                                            let payload =
                                                                reply.GetProperty("items").GetProperty "page"

                                                            for item in
                                                                payload.GetProperty("messages").EnumerateArray() do
                                                                let entryId =
                                                                    item.GetProperty("id").GetString()
                                                                    |> Option.ofObj
                                                                    |> Option.defaultValue ""

                                                                Expect.isTrue
                                                                    (seen.Add entryId)
                                                                    "cursor does not duplicate a message"

                                                            cursor <-
                                                                match payload.TryGetProperty "cursor" with
                                                                | true, value when
                                                                    value.ValueKind = JsonValueKind.String
                                                                    ->
                                                                    value.GetString() |> Option.ofObj
                                                                | _ -> None

                                                            paging <- cursor.IsSome

                                                        Expect.equal
                                                            seen.Count
                                                            16
                                                            "every retained context item is visible across byte-bounded pages"

                                                        // Page items carry previews; full text is read in chunks below, so the page count
                                                        // depends on preview sizes rather than message sizes.
                                                        Expect.isGreaterThanOrEqual pageNumber 1 "history was paged"

                                                        do!
                                                            send
                                                                client
                                                                (JsonFixture.objectValue
                                                                    [
                                                                        "kind", JsonFixture.value "history"
                                                                        "id", JsonFixture.value "anchored"
                                                                        "view", JsonFixture.value "conversation"
                                                                        "session_id", JsonFixture.value session
                                                                        "around", JsonFixture.value firstInput
                                                                        "page_size", JsonFixture.integer 20L
                                                                    ]
                                                                 |> _.GetRawText())


                                                        let! awaited73 =
                                                            receive
                                                                reader
                                                                (List.exists (fun item ->
                                                                    requestId item = Some "anchored"))

                                                        let anchored =
                                                            awaited73
                                                            |> List.find (fun item ->
                                                                requestId item = Some "anchored")
                                                            |> fun item ->
                                                                item.GetProperty("items").GetProperty "page"

                                                        Expect.isTrue
                                                            (ClientJson.array "messages" anchored
                                                             |> List.exists (fun item ->
                                                                 ClientJson.text "id" item = firstInput))
                                                            "byte trimming keeps the requested jump target visible"

                                                        Expect.equal
                                                            (ClientJson.text "cursor" anchored)
                                                            ""
                                                            "the anchored page reaches the oldest record"

                                                        do!
                                                            send
                                                                client
                                                                (JsonFixture.objectValue
                                                                    [
                                                                        "kind", JsonFixture.value "history"
                                                                        "id", JsonFixture.value "chunk"
                                                                        "view", JsonFixture.value "record_text"
                                                                        "session_id", JsonFixture.value session
                                                                        "record", JsonFixture.value firstInput
                                                                        "maximum_bytes", JsonFixture.integer 16_384L
                                                                    ]
                                                                 |> _.GetRawText())


                                                        let! awaited75 =
                                                            receive reader (fun items ->
                                                                items
                                                                |> List.exists (fun item ->
                                                                    kind item = "history"
                                                                    && requestId item = Some "chunk"))

                                                        let chunk =
                                                            awaited75
                                                            |> List.find (fun item ->
                                                                kind item = "history"
                                                                && requestId item = Some "chunk")
                                                            |> fun item ->
                                                                item.GetProperty("items").GetProperty "slice"

                                                        let offset = chunk.GetProperty("range_end").GetInt64()

                                                        do!
                                                            send
                                                                client
                                                                (ClientProtocol.encode (
                                                                    Request.ReadHistory(
                                                                        "next-chunk",
                                                                        {
                                                                            session = session
                                                                            view =
                                                                                HistoryReadView.RecordText(
                                                                                    RecordId.create firstInput,
                                                                                    RecordField.Text,
                                                                                    {
                                                                                        offset = offset
                                                                                        maximumBytes = 16_384
                                                                                    }
                                                                                )
                                                                        }
                                                                    )
                                                                ))

                                                        let! following =
                                                            receive
                                                                reader
                                                                (List.exists (fun item ->
                                                                    requestId item = Some "next-chunk"))

                                                        let continuation =
                                                            following
                                                            |> List.find (fun item ->
                                                                requestId item = Some "next-chunk")
                                                            |> fun item ->
                                                                item.GetProperty("items").GetProperty "slice"

                                                        Expect.equal
                                                            (continuation.GetProperty("range_start").GetInt64())
                                                            offset
                                                            "continuation starts on the same UTF-8 boundary"

                                                        Expect.equal
                                                            (continuation.GetProperty("range_end").GetInt64())
                                                            (offset * 2L)
                                                            "the byte budget applies to each continuation"

                                                        Expect.equal
                                                            (chunk.GetProperty("range_end").GetInt32())
                                                            16_383
                                                            "chunk ends at a UTF-8 boundary"

                                                        return
                                                            Expect.equal
                                                                (chunk.GetProperty("text").GetString())
                                                                (String.replicate 5_461 "界")
                                                                "chunk has exact text"
                                                    })
                                                (fun () ->
                                                    task {
                                                        stop.Cancel()
                                                        let! awaited76 = server.WaitAsync(TimeSpan.FromSeconds 5.)
                                                        return awaited76 |> ok
                                                    }))
                                    })

                        }
                    testCaseTask "a shared host replaces a stale socket and unlinks it on shutdown"
                    <| fun () ->
                        temporary (fun root ->
                            task {
                                let directory = Path.Combine(root, "data")
                                AgentDirectory.initialize directory
                                let path = Fixtures.leaveStaleSocket directory
                                Expect.isFalse (Fixtures.hasSharedHost directory) "the stale socket is not listening"
                                Expect.isTrue (File.Exists path) "discovery leaves cleanup to the supervisor"
                                use stop = new CancellationTokenSource()

                                let server =
                                    AgentBackend.start Fixtures.services directory None ignore ignore stop.Token

                                do!
                                    Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                do! waitBackend server directory
                                                use! stream = connect directory

                                                let reader =
                                                    BoundedLineReader(stream, ClientLimits.maxObjectUtf8Bytes)

                                                let! _ = receive reader (saw "host")
                                                return ()
                                            })
                                        (fun () ->
                                            task {
                                                stop.Cancel()
                                                let! outcome = server.WaitAsync(TimeSpan.FromSeconds 5.)
                                                return outcome |> ok
                                            })

                                Expect.isFalse (File.Exists path) "shutdown removes the bound socket"
                            })
                ]
        ]
