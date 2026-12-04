module Galatea.App.ClientTransportTests

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open System.Threading.Tasks.Sources
open Expecto
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Tui
open Galatea.App.Backend
open Galatea.App.Transport

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%O" error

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
    | None when
        TestJson.operation item = "session.message"
        && ClientJson.text "type" item = "event"
        ->
        "stored-message"
    | None -> TestJson.operation item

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
    |> List.exists (fun item -> kind item = "session.list" && requestId item = Some id)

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
                            (Protocol.decode
                                1024
                                "{\"v\":2,\"type\":\"request\",\"id\":\"a\",\"op\":\"session.message\",\"args\":{\"attachments\":[],\"context_only\":false,\"target\":{}},\"id\":\"b\"}")
                            (Error
                                {
                                    owner = ProblemOwner.Host
                                    code = ProblemCode.InvalidRequest
                                    text = "$.id is repeated"
                                })
                            "duplicate properties are rejected"

                        let missing =
                            Protocol.decode
                                1024
                                "{\"v\":2,\"type\":\"request\",\"id\":\"a\",\"op\":\"session.message\",\"args\":{\"attachments\":[],\"context_only\":false,\"target\":{\"kind\":\"session\",\"id\":\"s\"}}}"

                        match missing with
                        | Error problem ->
                            Expect.equal problem.id (Some "a") "valid request id correlates the error"
                            Expect.equal problem.text "$.args.text is required" "the missing member is named by path"
                        | _ -> failtest "Missing fields were accepted"

                        Expect.equal
                            (Protocol.decode
                                1024
                                "{\"v\":2,\"type\":\"request\",\"id\":\"a\",\"op\":\"session.list\",\"args\":{\"extra\":0,\"include_ended\":false,\"attention_only\":false}}")
                            (Error
                                {
                                    owner = ProblemOwner.Request "a"
                                    code = ProblemCode.InvalidRequest
                                    text = "$.args.extra is not a known field"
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
                                ServerFrame.Reply(
                                    HostReply.AvailableModels(
                                        "request",
                                        {
                                            provider = Some "openai"
                                            models = bounded
                                        }
                                    )
                                )

                            let line = NotificationLine.encode note
                            let bytes = line.bytes.ToArray()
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
                        let encoded = TestJson.text identity
                        use wire = JsonDocument.Parse encoded
                        Expect.equal (wire.RootElement.GetString()) identity.value "identity remains a JSON string"

                        Expect.equal
                            (TestJson.decode ProtocolCodecs.recordId wire.RootElement |> ok)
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
                                TestJson.text (
                                    TestJson.objectValue
                                        [
                                            "v", box (2)
                                            "type", box ("request")
                                            "id", box ("read")
                                            "op", box ("session.history")
                                            "args",
                                            box (
                                                (TestJson.objectValue
                                                    [
                                                        "session", box ("main")
                                                        "view",
                                                        box (
                                                            (TestJson.objectValue
                                                                [
                                                                    "kind", box ("record_text")
                                                                    "record", box (value)
                                                                    "field",
                                                                    box (TestJson.objectValue [ "kind", box "text" ])
                                                                    "range",
                                                                    box (
                                                                        (JsonElement.Parse
                                                                            """{"offset":0,"maximum_bytes":32768}""")
                                                                    )
                                                                ])
                                                        )
                                                    ])
                                            )
                                        ]
                                )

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

                            let json = TestJson.element page

                            Expect.equal
                                ((json.GetProperty("entries")[0]).GetProperty("selected").GetBoolean())
                                selected
                                "wire uses a boolean"

                            Expect.equal
                                ((TestJson.decode ProtocolCodecs.capabilityPage) json |> ok)
                                page
                                "tool entry survives decoding"

                        let decodeEntries entries =
                            use json =
                                JsonDocument.Parse("""{"session_id":"main","entries":[""" + entries + "]}")

                            (TestJson.decode ProtocolCodecs.capabilityPage) json.RootElement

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

                            let selector =
                                json.RootElement.GetProperty("args").GetProperty("view").GetProperty "field"

                            match field with
                            | RecordField.Part index ->
                                Expect.equal (selector.GetProperty("kind").GetString()) "part" "indexed field"
                                Expect.equal (selector.GetProperty("index").GetInt32()) index "part index"
                            | _ -> Expect.equal (selector.GetProperty("kind").GetString()) field.key "simple field"

                            Expect.equal (Protocol.decode 4096 wire |> ok) request "selector identity survives decoding"

                        for field in
                            [
                                """{"kind":"output"}"""
                                """{"kind":"part","index":-1}"""
                                """{"kind":"part","index":"no"}"""
                                """{"kind":"unknown"}"""
                                "\"part:0\""
                            ] do
                            let wire =
                                TestJson.text (
                                    TestJson.objectValue
                                        [
                                            "v", box (2)
                                            "type", box ("request")
                                            "id", box ("read")
                                            "op", box ("session.history")
                                            "args",
                                            box (
                                                (TestJson.objectValue
                                                    [
                                                        "session", box ("main")
                                                        "view",
                                                        box (
                                                            (TestJson.objectValue
                                                                [
                                                                    "kind", box ("record_text")
                                                                    "record", box ("record")
                                                                    "field", box (JsonElement.Parse(field: string))
                                                                    "range",
                                                                    box (
                                                                        (JsonElement.Parse
                                                                            """{"offset":0,"maximum_bytes":32768}""")
                                                                    )
                                                                ])
                                                        )
                                                    ])
                                            )
                                        ]
                                )

                            Expect.isError (Protocol.decode 4096 wire) "invalid selector rejected at boundary"

                    testCase "result replacement has no wire control"
                    <| fun () ->
                        let raw =
                            """{"v":2,"type":"request","id":"old-resolution","op":"session.control","args":{"session":"main","call":"call_old","resolution":"returned","text":"claimed success","kind":"resolve"}}"""

                        Expect.isError (Protocol.decode 4096 raw) "original uncertainty cannot be overwritten"
                    testCase "history read contracts retain large offsets and reject malformed ranges"
                    <| fun () ->
                        let wire =
                            """{"v":2,"type":"request","id":"read","op":"session.history","args":{"session":"session","view":{"kind":"record_text","record":"item","field":{"kind":"text"},"range":{"offset":4294967296,"maximum_bytes":4096}}}}"""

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
                                """{"v":2,"type":"request","id":"old","op":"session.history","args":{"session":"s"}}"""
                                """{"v":2,"type":"request","id":"old","op":"session.history","args":{"session":"s","view":{"kind":"conversation","conversation_query":{"max_bytes":12,"page_size":30}}}}"""
                                """{"v":2,"type":"request","id":"old","op":"session.history","args":{"session":"s","view":{"kind":"conversation","conversation_query":{"record":"m","page_size":30}}}}"""
                                """{"v":2,"type":"request","id":"old","op":"session.history","args":{"session":"s","view":{"kind":"conversation","conversation_query":{"page_size":33}}}}"""
                                """{"v":2,"type":"request","id":"old","op":"session.history","args":{"session":"s","view":{"kind":"conversation","conversation_query":{"page_size":30,"unused":false}}}}"""
                            ] do
                            match Protocol.decode 4096 invalid with
                            | Error error -> Expect.equal error.id (Some "old") "rejection retains request identity"
                            | Ok _ -> failtest "Removed or malformed history request was accepted."

                    testCase "provider kinds round trip and share the protocol key set"
                    <| fun () ->
                        for kind, key in
                            [
                                ProviderKind.Anthropic, "anthropic"
                                ProviderKind.OpenAi, "openai"
                                ProviderKind.OpenAiCompat, "openai-compat"
                                ProviderKind.ChatGpt, "chatgpt"
                            ] do
                            Expect.equal kind.key key "wire spelling"
                            Expect.equal (ProviderKind.tryParse key) (Ok kind) "provider parser"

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
                                    TestJson.text (
                                        TestJson.objectValue
                                            [
                                                "providers",
                                                box (
                                                    Map.ofList
                                                        [ "custom", (TestJson.objectValue [ "kind", box (value) ]) ]
                                                )
                                            ]
                                    )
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
                        let directory = TestJson.text (Path.GetFullPath ".")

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
                        let wire =
                            """{"v":2,"type":"request","id":"goal","op":"session.control","args":{"session":"main","kind":"goal"}}"""

                        match Protocol.decode 4096 wire with
                        | Error problem ->
                            Expect.equal problem.id (Some "goal") "the rejection identifies the request"

                            Expect.equal
                                problem.code
                                ProblemCode.InvalidRequest
                                "unsupported control operations are invalid"

                            Expect.stringStarts
                                problem.text
                                "$.args.kind is not a known case"
                                "the control tag is unsupported"
                        | Ok _ -> failtest "The obsolete goal control was accepted"

                    testCase "active controls reject unknown fields"
                    <| fun () ->
                        let wire =
                            """{"v":2,"type":"request","id":"cancel","op":"session.control","args":{"session":"main","extra":0,"kind":"cancel"}}"""

                        match Protocol.decode 4096 wire with
                        | Error problem ->
                            Expect.equal
                                problem.text
                                "$.args.extra is not a known field"
                                "the control rejects the extra field"
                        | Ok _ -> failtest "The active control accepted an unknown field"

                    testCase "wire requests reject duplicate headers and unsupported fields"
                    <| fun () ->
                        let directory = TestJson.text (Galatea.App.TestPaths.absolutePath "/project")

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
                            """{"v":2,"type":"request","id":"one","op":"session.message","args":{"text":"context","context_only":true,"attachments":[],"target":{"kind":"session","id":"session-123"}}}"""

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
                                """{"v":2,"type":"request","id":"two","op":"session.message","args":{"text":"x","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"root","setup":{},"id":"child"}}}""")
                            "mutually exclusive targets are enforced"

                    testCase "host instance and launch mode are explicit and strictly decoded"
                    <| fun () ->
                        for mode in [ HostMode.Standalone; HostMode.Shared ] do
                            let value =
                                ServerFrame.Event(
                                    HostEvent.Host
                                        {
                                            instance = "host-instance"
                                            mode = mode
                                        }
                                )

                            let decoded = Protocol.encode value |> ClientProtocol.decode 4096 |> ok
                            Expect.equal decoded value "the transport preserves ownership mode"
                            Expect.isNone (Response.requestId decoded) "host metadata cannot acknowledge a request"

                        for raw in
                            [
                                """{"v":2,"type":"event","event":"host.hello","data":{"instance":"a"}}"""
                                """{"v":2,"type":"event","event":"host.hello","data":{"mode":{"kind":"shared"}}}"""
                                """{"v":2,"type":"event","event":"host.hello","data":{"instance":"a","mode":{"kind":"other"}}}"""
                                """{"v":2,"type":"event","event":"host.hello","data":{"instance":1,"mode":{"kind":"shared"}}}"""
                                """{"v":2,"type":"event","event":"host.hello","data":{"instance":"a","mode":false}}"""
                                """{"v":2,"type":"event","event":"host.hello","data":{"instance":"a","mode":{"kind":"shared"},"mode":{"kind":"standalone"}}}"""
                                """{"v":2,"type":"event","event":"host.hello","data":{"instance":"a","mode":{"kind":"shared"},"extra":true}}"""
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
                                Request.DeleteSession("d", SessionTarget.ofSelector "root", false)
                                Request.DeleteSession("f", SessionTarget.ofSelector "root", true)
                            ]

                        for request in requests do
                            Expect.equal (decode (ClientProtocol.encode request)) (Ok request) "request round trip"

                        for line in
                            [
                                """{"v":2,"type":"request","id":"u","op":"session.subscribe","args":{}}"""
                                """{"v":2,"type":"request","id":"u","op":"session.subscribe","args":{}}"""
                            ] do
                            Expect.equal (decode line) (Ok(Request.Subscribe("u", None))) "absent or null unsubscribes"

                        Expect.equal
                            (decode
                                """{"v":2,"type":"request","id":"d","op":"session.delete","args":{"session_id":"root","force":false}}""")
                            (Ok(Request.DeleteSession("d", "root", false)))
                            "force defaults to false"

                        for invalid in
                            [
                                """{"v":2,"type":"request","id":"bad","op":"session.subscribe","args":{"session_id":" "}}"""
                                """{"v":2,"type":"request","id":"bad","op":"session.subscribe","args":{"session_id":1}}"""
                                """{"v":2,"type":"request","id":"bad","op":"session.subscribe","args":{"session":"root"}}"""
                                """{"v":2,"type":"request","id":"bad","op":"host.status","args":{"unknown":false}}"""
                                """{"v":2,"type":"request","id":"bad","op":"session.delete","args":{"force":true}}"""
                                """{"v":2,"type":"request","id":"bad","op":"session.delete","args":{"session_id":"root","force":null}}"""
                                """{"v":2,"type":"request","id":"bad","op":"session.delete","args":{"session_id":"root","force":"true"}}"""
                            ] do
                            match decode invalid with
                            | Error problem ->
                                Expect.equal problem.id (Some "bad") "invalid requests retain their ID"
                                Expect.equal problem.code ProblemCode.InvalidRequest "strict failure"
                            | Ok request -> failtestf "Unexpected valid request: %O" request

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

                        let encodeTitle title =
                            let row =
                                { status.sessions.Head with
                                    title = Some title
                                }

                            Protocol.encode (
                                ServerFrame.Reply(HostReply.HostStatus("h", { status with sessions = [ row ] }))
                            )

                        let boundary = String.replicate 128 "🌊"
                        Expect.isOk (notification (encodeTitle boundary)) "512-byte title"

                        Expect.throwsT<ArgumentException>
                            (fun () -> encodeTitle (boundary + "x") |> ignore)
                            "513-byte title"

                        let replies =
                            [
                                ServerFrame.Reply(HostReply.Subscribed("s", Some(SessionTarget.ofSelector "new-root")))
                                ServerFrame.Reply(HostReply.Subscribed("u", None))
                                ServerFrame.Reply(HostReply.HostStatus("h", status))
                                ServerFrame.Reply(HostReply.Deleted("d", SessionTarget.ofSelector "root", 2))
                                ServerFrame.Reply(HostReply.Deleted("f", SessionTarget.ofSelector "root", 3))
                            ]

                        for request, reply in List.zip requests replies do
                            Expect.equal (notification (Protocol.encode reply)) (Ok reply) "response round trip"
                            Expect.isTrue (Response.matches request reply) "correlated response"

                        use subscribed = JsonDocument.Parse(Protocol.encode replies.Head)

                        Expect.equal
                            (subscribed.RootElement.GetProperty("result").GetProperty("session_id").GetString())
                            (SessionTarget.ofSelector "new-root")
                            "canonical wire ID"

                        Expect.isFalse
                            (Response.matches requests[0] replies[1])
                            "another subscription acknowledgement cannot settle this request"

                        for invalid in
                            [
                                """{"v":2,"type":"reply","id":"bad","result":{"op":"session.subscribe","session_id":null}}"""
                                """{"v":2,"type":"reply","id":"bad","result":{"op":"session.subscribe","session":"root"}}"""
                                """{"v":2,"type":"reply","id":"bad","result":{"op":"host.status","status":{"pid":321}}}"""
                                """{"v":2,"type":"reply","id":"bad","result":{"op":"session.delete","session_id":"root","deleted_count":"2"}}"""
                                """{"v":2,"type":"reply","id":"bad","result":{"op":"session.delete","session_id":"root","deleted_count":2,"extra":0}}"""
                            ] do
                            match notification invalid with
                            | Ok(ServerFrame.Problem problem) ->
                                Expect.equal problem.id (Some "bad") "invalid responses retain their ID"
                                Expect.equal problem.code ProblemCode.InvalidRequest "strict failure"
                            | other -> failtestf "Expected invalid response, got %O" other

                    testCase "quit agent is a strict host request with a correlated shutdown receipt"
                    <| fun () ->
                        let request = Request.QuitAgent "stop-host"

                        Expect.equal
                            (ClientProtocol.encode request |> Protocol.decode 4096 |> ok)
                            request
                            "typed host action"

                        let notification = ServerFrame.Reply(HostReply.Quitting "stop-host")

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
                                """{"v":2,"type":"request","id":"x","op":"host.quit","args":{"session_id":"s"}}"""
                                """{"v":2,"type":"request","id":"","op":"host.quit","args":{}}"""
                                """{"v":2,"type":"request","id":"x","op":"host.quit","args":{},"id":"y"}"""
                            ] do
                            Expect.isError
                                (Protocol.decode 4096 raw)
                                "host action has no Session target or ambiguous identity"

                        match
                            ClientProtocol.decode
                                4096
                                """{"v":2,"type":"reply","id":"x","result":{"op":"host.quit","complete":true}}"""
                        with
                        | Ok(ServerFrame.Problem error) ->
                            Expect.equal
                                (error.id, error.code)
                                (Some "x", ProblemCode.InvalidRequest)
                                "strict correlated rejection"
                        | other -> failtestf "Unexpected shutdown receipt %O" other

                    testCase "typed query notifications cross the client codec"
                    <| fun () ->
                        let entry: Galatea.Protocol.SessionListEntry =
                            {
                                snapshot = QueryResponseFixtures.snapshot "s" |> SessionSummary.ofDetail
                                activity = "Idle"
                                priority = 2L
                                last_activity = 0L
                            }

                        for value in
                            [
                                ServerFrame.Reply(
                                    HostReply.Sessions("query-id", SessionPage.create [ entry ] (Some "next"))
                                )
                                ServerFrame.Event(
                                    HostEvent.Session
                                        { QueryResponseFixtures.snapshot "s" with
                                            context =
                                                {
                                                    estimated_tokens = None
                                                    window_tokens = 0L
                                                }
                                        }
                                )
                                ServerFrame.Reply(
                                    HostReply.Capabilities("query-id", QueryResponseFixtures.capabilities "s")
                                )
                                ServerFrame.Reply(HostReply.Renamed("query-id", "s"))
                            ] do
                            Expect.equal
                                (Protocol.encode value |> ClientProtocol.decode 1_048_576 |> ok)
                                value
                                "typed result survives transport"

                    testCase "malformed query replies retain the request identity"
                    <| fun () ->
                        let entry: Galatea.Protocol.SessionListEntry =
                            {
                                snapshot = QueryResponseFixtures.snapshot "s" |> SessionSummary.ofDetail
                                activity = "Idle"
                                priority = 2L
                                last_activity = 0L
                            }

                        let page entries =
                            TestJson.text (SessionPage.create entries None)

                        let missing field =
                            let root = System.Text.Json.Nodes.JsonNode.Parse(page [ entry ]) |> nonNull

                            let snapshot =
                                ((nonNull root["entries"]).AsArray()[0] |> nonNull)["summary"] |> nonNull

                            Expect.isTrue (snapshot.AsObject().Remove field) "removed a required summary field"
                            root.ToJsonString()

                        for kind, body in
                            [
                                "session.list", missing "selector"
                                "session.list", missing "workspace"
                                "session.list", missing "state"
                                "session.list", """{"entries":null}"""
                                "settings", """{"entries":[]}"""
                                "settings.capabilities", """{"entries":null}"""
                            ] do
                            let wire =
                                sprintf
                                    """{"v":2,"type":"reply","id":"request-id","result":{"op":"%s","items":%s}}"""
                                    kind
                                    body

                            match ClientProtocol.decode 1_048_576 wire |> ok with
                            | ServerFrame.Problem problem ->
                                Expect.equal problem.id (Some "request-id") "invalid payload remains correlated"
                            | reply -> failtestf "malformed %s response accepted: %O" kind reply

                    testCase "rename receipts match the canonical root ID and request ID"
                    <| fun () ->
                        let request =
                            Request.Rename(
                                "rename",
                                {
                                    session_id = SessionTarget.ofSelector "main"
                                    title = "Title"
                                }
                            )

                        Expect.isFalse
                            (Response.matches request (ServerFrame.Reply(HostReply.Renamed("other", "session-id"))))
                            "another request cannot acknowledge this rename"

                        Expect.isTrue
                            (Response.matches
                                request
                                (ServerFrame.Reply(HostReply.Renamed("rename", SessionTarget.ofSelector "main"))))
                            "the receipt carries the canonical Session ID"

                    testCase "answer receipts match the question and canonical root ID"
                    <| fun () ->
                        let request =
                            Request.Answer("answer", SessionTarget.ofSelector "main", "turn/question", "Yes")

                        Expect.isTrue
                            (Response.matches
                                request
                                (ServerFrame.Reply(
                                    HostReply.Accepted(
                                        AdmissionKind.Answer,
                                        "answer",
                                        SessionTarget.ofSelector "main",
                                        "turn/question",
                                        1L
                                    )
                                )))
                            "the receipt carries the canonical Session ID and the answered question"

                        Expect.isFalse
                            (Response.matches
                                request
                                (ServerFrame.Reply(
                                    HostReply.Accepted(
                                        AdmissionKind.Answer,
                                        "answer",
                                        SessionTarget.ofSelector "main",
                                        "turn/other",
                                        1L
                                    )
                                )))
                            "a receipt for another question cannot acknowledge the answer"

                        Expect.isFalse
                            (Response.matches
                                request
                                (ServerFrame.Reply(
                                    HostReply.Accepted(AdmissionKind.Answer, "other", "session-id", "turn/question", 1L)
                                )))
                            "another request cannot acknowledge this answer"

                    testCase "obsolete initialization messages are rejected"
                    <| fun () ->
                        Expect.isError
                            (Protocol.decode 4096 """{"kind":"initialize","id":"old","workdir":"/tmp"}""")
                            "initialization is no longer an action"

                        Expect.isError
                            (ClientProtocol.decode 4096 """{"kind":"ready","id":"old","items":[]}""")
                            "readiness uses a read-only query"

                    testCase "NDJSON accepts exactly one MiB of escaped JSON and charges its LF separately"
                    <| fun () ->
                        let frame padding =
                            ServerFrame.Reply(HostReply.Btw("limit", "s", "猫\n" + String('x', padding)))

                        let overhead = (NotificationLine.encode (frame 0)).bytes.Length - 1
                        let exact = frame (ClientLimits.maxObjectUtf8Bytes - overhead)
                        let line = NotificationLine.encode exact

                        Expect.equal
                            line.bytes.Length
                            (ClientLimits.maxObjectUtf8Bytes + 1)
                            "LF follows a full-size object"

                        Expect.equal
                            (Encoding.UTF8.GetString(line.bytes.Span))
                            (Protocol.encode exact + "\n")
                            "identical JSON and one LF"

                        let large =
                            NotificationLine.encode (frame (ClientLimits.maxObjectUtf8Bytes - overhead + 1))

                        Expect.equal
                            large.sourceBytes
                            (int64 line.bytes.Length + 1L)
                            "source size survives the correlated refusal"

                        match
                            ClientProtocol.decode
                                ClientLimits.maxObjectUtf8Bytes
                                (Encoding.UTF8.GetString(large.bytes.Span))
                        with
                        | Ok(ServerFrame.Problem problem) ->
                            Expect.equal
                                (problem.id, problem.code)
                                (Some "limit", ProblemCode.TooLarge)
                                "correlated size refusal"
                        | other -> failtestf "expected a size refusal, got %O" other

                    testCase "Group snapshot handoff charges the source size of a bounded refusal"
                    <| fun () ->
                        let mutable disconnected = false

                        let subscription =
                            ChannelSubscription(ignore, _.sourceBytes, fun () -> disconnected <- true)

                        let event =
                            ServerFrame.Event(
                                HostEvent.GroupDelta("g", "s", "agent", String('x', ClientLimits.maxObjectUtf8Bytes))
                            )

                        let frame = NotificationLine.encode event
                        subscription.Start(Some "g")

                        for _ in 1L .. ClientTransports.outputBytes / frame.sourceBytes do
                            subscription.Publish(event, frame)

                        Expect.isFalse disconnected "the handoff admits all original frames within its budget"
                        subscription.Publish(event, frame)
                        Expect.isTrue disconnected "an extra event evicts the stalled subscriber"

                    testCaseTask "an oversized query returns a correlated problem within the client line limit"
                    <| fun () ->
                        task {
                            use output = new MemoryStream()
                            use writer = new ClientOutput(output, 2_000_000L, ignore, CancellationToken.None)
                            let payload = String.replicate 1_100_000 "x"

                            writer.Send(
                                NotificationLine.encode (
                                    ServerFrame.Reply(HostReply.Btw("large-query", "session", payload))
                                )
                            )

                            do! writer.Complete()
                            let line = Encoding.UTF8.GetString(output.ToArray()).Trim()

                            Expect.isLessThan
                                (Encoding.UTF8.GetByteCount line)
                                1_048_576
                                "fallback fits the client decoder"

                            match ClientProtocol.decode 1_048_576 line with
                            | Ok(ServerFrame.Problem problem) ->
                                Expect.equal problem.id (Some "large-query") "the error remains correlated"
                            | other -> failtestf "expected a correlated output-size problem: %O" other
                        }

                    testCaseTask "the output pump consumes each synchronously completed write"
                    <| fun () ->
                        task {
                            let mutable consumed = 0

                            let result =
                                { new IValueTaskSource with
                                    member _.GetStatus _ = ValueTaskSourceStatus.Succeeded
                                    member _.GetResult _ = consumed <- consumed + 1
                                    member _.OnCompleted(_, _, _, _) = failtest "write already completed"
                                }

                            use output =
                                { new MemoryStream() with
                                    override _.WriteAsync(_: ReadOnlyMemory<byte>, _: CancellationToken) =
                                        ValueTask(result, 0s)
                                }

                            use writer = new ClientOutput(output, 4096L, ignore, CancellationToken.None)

                            let line =
                                NotificationLine.encode (ServerFrame.Reply(HostReply.Btw("id", "s", "text")))

                            writer.Send line
                            writer.Send line
                            do! writer.Complete()
                            Expect.equal consumed 2 "release each pooled stream write exactly once"
                        }

                    testCaseTask "a blocked writer cannot hold execution producers or grow its output queue"
                    <| fun () ->
                        task {
                            let entered =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let blocked =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            use output =
                                { new MemoryStream() with
                                    override _.WriteAsync(_: ReadOnlyMemory<byte>, cancellation: CancellationToken) =
                                        entered.TrySetResult() |> ignore
                                        ValueTask(blocked.Task.WaitAsync(cancellation))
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
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Host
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
                                                                ("""{"v":2,"type":"request","id":"seed","op":"session.message","args":{"text":"saved context","context_only":true,"attachments":[],"target":{"kind":"selector","selector":"archived","setup":{"workdir":"""
                                                                 + TestJson.text (root)
                                                                 + "}}}}")
                                                                "session.message"

                                                        let session =
                                                            (TestJson.payload admitted)
                                                                .GetProperty("session")
                                                                .GetString()

                                                        let control id name extra =
                                                            task {
                                                                let! _ =
                                                                    sendAndReceive
                                                                        id
                                                                        ("{\"v\":2,\"type\":\"request\",\"op\":\"session.control\",\"id\":"
                                                                         + TestJson.text (id)
                                                                         + ",\"args\":{\"session\":"
                                                                         + TestJson.text (session)
                                                                         + ",\"kind\":"
                                                                         + TestJson.text (name)
                                                                         + extra
                                                                         + "}}")
                                                                        "session.control"

                                                                return ()
                                                            }

                                                        do! control "budget-archived" "budget" ",\"tokens\":1200"

                                                        do! control "close-archived" "close" ""

                                                        let lookup id includeEnded =
                                                            task {
                                                                let! awaited32 =
                                                                    sendAndReceive
                                                                        id
                                                                        ("{\"v\":2,\"type\":\"request\",\"op\":\"session.list\",\"id\":"
                                                                         + TestJson.text (id)
                                                                         + ",\"args\":{\"attention_only\":false,\"session_id\":"
                                                                         + TestJson.text (session)
                                                                         + ",\"include_ended\":"
                                                                         + (if includeEnded then "true" else "false")
                                                                         + "}}")
                                                                        "session.list"

                                                                return
                                                                    awaited32
                                                                    |> fun item ->
                                                                        (TestJson.payload item).GetProperty("items")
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

                                                        let snapshot = (entries[0]).GetProperty "summary"

                                                        let! detailReply =
                                                            sendAndReceive
                                                                "detail"
                                                                (ClientProtocol.encode (
                                                                    Request.GetSession("detail", nonNull session)
                                                                ))
                                                                "session.get"

                                                        let detail =
                                                            (TestJson.payload detailReply).GetProperty "detail"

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
                                                            (detail.GetProperty("budget_limit").GetInt64())
                                                            1200L
                                                            "retained budget is available"

                                                        Expect.equal
                                                            (detail
                                                                .GetProperty("binding")
                                                                .GetProperty("tools")
                                                                .ValueKind)
                                                            JsonValueKind.Array
                                                            "retained tool binding is available"

                                                        // Session IDs are plain names; an unknown one is an empty, correlated result.
                                                        let! missing =
                                                            sendAndReceive
                                                                "missing-id"
                                                                "{\"v\":2,\"type\":\"request\",\"id\":\"missing-id\",\"op\":\"session.list\",\"args\":{\"session_id\":\"missing\",\"include_ended\":true,\"attention_only\":false}}"
                                                                "session.list"

                                                        return
                                                            Expect.equal
                                                                ((TestJson.payload missing)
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
                                                            "{\"v\":2,\"type\":\"request\",\"id\":\"message-one\",\"op\":\"session.message\",\"args\":{\"text\":\"hello from A\",\"attachments\":[],\"context_only\":false,\"target\":{\"kind\":\"selector\",\"selector\":\"main\",\"setup\":{\"workdir\":"
                                                            + TestJson.text (root)
                                                            + "}}}}"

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
                                                                        """{"v":2,"type":"request","id":"a-sub","op":"session.subscribe","args":{"session_id":"main"}}"""

                                                                do!
                                                                    send
                                                                        second
                                                                        """{"v":2,"type":"request","id":"b-sub","op":"session.subscribe","args":{"session_id":"main"}}"""

                                                                let! _ =
                                                                    receive readerB (fun items ->
                                                                        items
                                                                        |> List.exists (fun item ->
                                                                            kind item = "session.subscribe"
                                                                            && requestId item = Some "b-sub"))

                                                                do! send first message

                                                                let! receivedA =
                                                                    receive readerA (fun items ->
                                                                        saw "session.message" items
                                                                        && saw "reply" items)

                                                                let accepted =
                                                                    receivedA
                                                                    |> List.find (fun item ->
                                                                        kind item = "session.message")

                                                                do!
                                                                    send
                                                                        second
                                                                        """{"v":2,"type":"request","id":"query-b","op":"session.list","args":{"include_ended":false,"attention_only":false}}"""


                                                                let! receivedB =
                                                                    receive readerB (fun items ->
                                                                        query "query-b" items && saw "reply" items)


                                                                Expect.isFalse
                                                                    (receivedB
                                                                     |> List.exists (fun item ->
                                                                         kind item = "session.message"))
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
                                                                    "session.list"
                                                                    "the actual TUI opening request is accepted by the backend"

                                                                Expect.equal
                                                                    ((TestJson.payload listed)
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
                                                            receive reader (fun items -> saw "session.updated" items)

                                                        Expect.equal
                                                            ((initial
                                                              |> List.find (fun item -> kind item = "session.updated"))
                                                                .GetProperty("data")
                                                                .GetProperty("summary")
                                                                .GetProperty("selector")
                                                                .GetString())
                                                            "main"
                                                            "reconnect sends a saved Session snapshot"

                                                        do! send reopened message

                                                        do!
                                                            send
                                                                reopened
                                                                """{"v":2,"type":"request","id":"after-redelivery","op":"session.list","args":{"include_ended":false,"attention_only":false}}"""

                                                        let! repeated = receive reader (query "after-redelivery")

                                                        let receipt =
                                                            repeated
                                                            |> List.find (fun item -> kind item = "session.message")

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
                                                                """{"v":2,"type":"request","id":"sub","op":"session.subscribe","args":{"session_id":"one"}}"""

                                                        do!
                                                            send
                                                                client
                                                                (TestJson.text (
                                                                    TestJson.objectValue
                                                                        [
                                                                            "v", box (2)
                                                                            "type", box ("request")
                                                                            "id", box ("context")
                                                                            "op", box ("session.message")
                                                                            "args",
                                                                            box (
                                                                                (TestJson.objectValue
                                                                                    [
                                                                                        "text", box ("shell output")
                                                                                        "context_only", box (true)
                                                                                        "attachments", box ([])
                                                                                        "target",
                                                                                        box (
                                                                                            (TestJson.objectValue
                                                                                                [
                                                                                                    "kind",
                                                                                                    box ("selector")
                                                                                                    "selector",
                                                                                                    box ("one")
                                                                                                    "setup",
                                                                                                    box (
                                                                                                        (TestJson
                                                                                                            .objectValue
                                                                                                            [
                                                                                                                "workdir",
                                                                                                                box (
                                                                                                                    root
                                                                                                                )
                                                                                                            ])
                                                                                                    )
                                                                                                ])
                                                                                        )
                                                                                    ])
                                                                            )
                                                                        ]
                                                                ))

                                                        let! awaited56 = receive reader (saw "session.message")

                                                        let accepted =
                                                            awaited56
                                                            |> List.find (fun item -> kind item = "session.message")

                                                        let sessionId =
                                                            (TestJson.payload accepted)
                                                                .GetProperty("session")
                                                                .GetString()

                                                        do!
                                                            send
                                                                client
                                                                """{"v":2,"type":"request","id":"state","op":"session.list","args":{"include_ended":false,"attention_only":false}}"""

                                                        let! awaited58 = receive reader (query "state")

                                                        let states =
                                                            awaited58
                                                            |> List.find (fun item -> requestId item = Some "state")
                                                            |> fun item ->
                                                                (TestJson.payload item)
                                                                    .GetProperty("items")
                                                                    .GetProperty("entries")
                                                                    .EnumerateArray()
                                                                |> Seq.map (fun entry -> entry.GetProperty "summary")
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
                                                                (TestJson.text (
                                                                    TestJson.objectValue
                                                                        [
                                                                            "v", box (2)
                                                                            "type", box ("request")
                                                                            "id", box ("guidance")
                                                                            "op", box ("session.message")
                                                                            "args",
                                                                            box (
                                                                                (TestJson.objectValue
                                                                                    [
                                                                                        "text", box ("hello")
                                                                                        "attachments", box ([])
                                                                                        "context_only", box (false)
                                                                                        "target",
                                                                                        box (
                                                                                            (TestJson.objectValue
                                                                                                [
                                                                                                    "kind",
                                                                                                    box ("session")
                                                                                                    "id",
                                                                                                    box (sessionId)
                                                                                                ])
                                                                                        )
                                                                                    ])
                                                                            )
                                                                        ]
                                                                ))


                                                        let! events =
                                                            receive reader (fun items ->
                                                                saw "session.message" items && saw "reply" items)

                                                        let reply =
                                                            events |> List.find (fun item -> kind item = "reply")

                                                        let expected =
                                                            "stream:"
                                                            + reply
                                                                .GetProperty("data")
                                                                .GetProperty("parent")
                                                                .GetString()

                                                        do!
                                                            send
                                                                client
                                                                (TestJson.text (
                                                                    TestJson.objectValue
                                                                        [
                                                                            "v", box (2)
                                                                            "type", box ("request")
                                                                            "id", box ("history")
                                                                            "op", box ("session.history")
                                                                            "args",
                                                                            box (
                                                                                (TestJson.objectValue
                                                                                    [
                                                                                        "session", box (sessionId)
                                                                                        "view",
                                                                                        box (
                                                                                            (JsonElement.Parse
                                                                                                """{"kind":"conversation","conversation_query":{"page_size":30}}""")
                                                                                        )
                                                                                    ])
                                                                            )
                                                                        ]
                                                                ))


                                                        let! awaited62 =
                                                            receive reader (fun items ->
                                                                items
                                                                |> List.exists (fun item ->
                                                                    kind item = "session.history"
                                                                    && requestId item = Some "history"))

                                                        let history =
                                                            awaited62
                                                            |> List.find (fun item ->
                                                                kind item = "session.history"
                                                                && requestId item = Some "history")
                                                            |> fun item ->
                                                                match
                                                                    ClientProtocol.decode
                                                                        16_777_216
                                                                        (item.GetRawText())
                                                                with
                                                                | Ok(ServerFrame.Reply(HostReply.History(_,
                                                                                                         _,
                                                                                                         HistoryReply.Conversation page))) ->
                                                                    Galatea.Tui.RecordProjection.items
                                                                        page.messages
                                                                        page.tasks
                                                                | other ->
                                                                    failtestf
                                                                        "expected a conversation page, got %O"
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
                                                            let destination =
                                                                match target with
                                                                | None ->
                                                                    MessageTarget.Selector(
                                                                        "large",
                                                                        { SessionSetup.empty with
                                                                            workdir = Some root
                                                                        }
                                                                    )
                                                                | Some session -> MessageTarget.Session session

                                                            ClientProtocol.encode (
                                                                Request.Message
                                                                    {
                                                                        id = id
                                                                        target = destination
                                                                        text = body
                                                                        attachments = []
                                                                        context_only = true
                                                                        require_idle = None
                                                                        idle_overrides = None
                                                                    }
                                                            )

                                                        do! send client (message "large-0" None)

                                                        let! awaited67 =
                                                            receive reader (fun items ->
                                                                items
                                                                |> List.exists (fun item ->
                                                                    kind item = "session.message"
                                                                    && requestId item = Some "large-0"))

                                                        let first =
                                                            awaited67
                                                            |> List.find (fun item ->
                                                                kind item = "session.message"
                                                                && requestId item = Some "large-0")

                                                        let session =
                                                            (TestJson.payload first)
                                                                .GetProperty("session")
                                                                .GetString()
                                                            |> Option.ofObj
                                                            |> Option.defaultValue ""

                                                        let firstInput =
                                                            (TestJson.payload first).GetProperty("input").GetString()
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
                                                                    kind item = "session.message"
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

                                                            do!
                                                                send
                                                                    client
                                                                    (ClientProtocol.encode (
                                                                        Request.ReadHistory(
                                                                            id,
                                                                            {
                                                                                session = session
                                                                                view =
                                                                                    HistoryReadView.Conversation
                                                                                        { ConversationQuery.empty with
                                                                                            cursor = cursor
                                                                                            pageSize = 20
                                                                                        }
                                                                            }
                                                                        )
                                                                    ))

                                                            let! awaited71 =
                                                                receive reader (fun items ->
                                                                    items
                                                                    |> List.exists (fun item ->
                                                                        kind item = "session.history"
                                                                        && requestId item = Some id))

                                                            let reply =
                                                                awaited71
                                                                |> List.find (fun item ->
                                                                    kind item = "session.history"
                                                                    && requestId item = Some id)

                                                            Expect.isLessThan
                                                                (Encoding.UTF8.GetByteCount(reply.GetRawText()))
                                                                1_048_576
                                                                "notification fits client line limit"

                                                            let payload =
                                                                (TestJson.payload reply)
                                                                    .GetProperty("items")
                                                                    .GetProperty
                                                                    "page"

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
                                                                (ClientProtocol.encode (
                                                                    Request.ReadHistory(
                                                                        "anchored",
                                                                        {
                                                                            session = session
                                                                            view =
                                                                                HistoryReadView.Conversation
                                                                                    { ConversationQuery.empty with
                                                                                        around =
                                                                                            Some(
                                                                                                RecordId.create
                                                                                                    firstInput
                                                                                            )
                                                                                        pageSize = 20
                                                                                    }
                                                                        }
                                                                    )
                                                                ))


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
                                                                (TestJson.payload item)
                                                                    .GetProperty("items")
                                                                    .GetProperty
                                                                    "page"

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
                                                                (ClientProtocol.encode (
                                                                    Request.ReadHistory(
                                                                        "chunk",
                                                                        {
                                                                            session = session
                                                                            view =
                                                                                HistoryReadView.RecordText(
                                                                                    RecordId.create firstInput,
                                                                                    RecordField.Text,
                                                                                    {
                                                                                        offset = 0L
                                                                                        maximumBytes = 16384
                                                                                    }
                                                                                )
                                                                        }
                                                                    )
                                                                ))


                                                        let! awaited75 =
                                                            receive reader (fun items ->
                                                                items
                                                                |> List.exists (fun item ->
                                                                    kind item = "session.history"
                                                                    && requestId item = Some "chunk"))

                                                        let chunk =
                                                            awaited75
                                                            |> List.find (fun item ->
                                                                kind item = "session.history"
                                                                && requestId item = Some "chunk")
                                                            |> fun item ->
                                                                (TestJson.payload item)
                                                                    .GetProperty("items")
                                                                    .GetProperty
                                                                    "slice"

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
                                                                (TestJson.payload item)
                                                                    .GetProperty("items")
                                                                    .GetProperty
                                                                    "slice"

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

                                                let! _ = receive reader (saw "host.hello")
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
