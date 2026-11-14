module Galatea.App.ClientTransportTests

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels
open Expecto
open Microsoft.FSharp.Reflection
open Galatea.Json
open Galatea.Protocol
open Galatea.Core
open Galatea.Runtime
open Galatea.Tui

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-clients-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            Directory.Delete(root, true)
    }

let private kind (item: JsonElement) = item.GetProperty("kind").GetString()

let private requestId (item: JsonElement) =
    match item.TryGetProperty "id" with
    | true, value -> value.GetString() |> Option.ofObj
    | _ -> None

// Preserve the server contract scenarios while using the production HTTP client.
type private ClientStream(connection: IClientConnection) =
    inherit Stream()
    let lifetime = new CancellationTokenSource()
    let packets = Channel.CreateUnbounded<byte array>()
    let mutable remaining = ReadOnlyMemory<byte>.Empty

    let reader =
        task {
            try
                let mutable reading = true

                while reading do
                    let! packet = connection.Read lifetime.Token

                    match packet with
                    | None -> reading <- false
                    | Some result ->
                        let notification = result |> ok

                        do!
                            packets.Writer.WriteAsync(
                                Encoding.UTF8.GetBytes(Protocol.encode notification + "\n"),
                                lifetime.Token
                            )

                packets.Writer.TryComplete() |> ignore
            with error ->
                packets.Writer.TryComplete error |> ignore
        }

    override _.CanRead = true
    override _.CanWrite = true
    override _.CanSeek = false
    override _.Length = raise (NotSupportedException())

    override _.Position
        with get () = raise (NotSupportedException())
        and set _ = raise (NotSupportedException())

    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength _ = raise (NotSupportedException())
    override _.Flush() = ()
    override _.Read(_, _, _) = raise (NotSupportedException())

    override _.ReadAsync(buffer: Memory<byte>, cancellation) =
        ValueTask<int>(
            task {
                if remaining.IsEmpty then
                    let! next = packets.Reader.ReadAsync cancellation
                    remaining <- ReadOnlyMemory next

                let count = min remaining.Length buffer.Length
                remaining.Slice(0, count).CopyTo buffer
                remaining <- remaining.Slice count
                return count
            }
        )

    override _.Write(_, _, _) = raise (NotSupportedException())

    override _.WriteAsync(bytes: ReadOnlyMemory<byte>, cancellation) =
        ValueTask(
            task {
                let request =
                    Encoding.UTF8.GetString(bytes.Span).Trim() |> Protocol.decode 1_048_576 |> ok

                let! result = connection.Send(request, cancellation)
                return result |> ok
            }
            :> Task
        )

    override _.DisposeAsync() =
        ValueTask(
            task {
                lifetime.Cancel()
                do! connection.Close()
                do! reader
                lifetime.Dispose()
            }
            :> Task
        )

let private connect path =
    task {
        let directory = Path.GetDirectoryName(path: string) |> Option.ofObj |> Option.get
        let! connection = HttpClientConnection.Attach(directory, CancellationToken.None)
        let connection = connection |> Result.defaultWith failtest
        return new ClientStream(connection)
    }

let private send (stream: Stream) text =
    task {
        do! stream.WriteAsync(ReadOnlyMemory(Encoding.UTF8.GetBytes(text + "\n")))
        return stream.Flush()
    }

let private receive (reader: LineReader) until =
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
        let until = DateTime.UtcNow.AddSeconds 5.

        while not (File.Exists path) && not server.IsCompleted && DateTime.UtcNow < until do
            do! System.Threading.Tasks.Task.Delay(5)

        if server.IsCompleted then
            let! awaited9 = server
            awaited9 |> ok

        return Expect.isTrue (File.Exists path) "server became available"
    }

/// Models stdin that ignores cancellation until its handle is closed.
type private UncancellableInput() =
    inherit Stream()

    let entered =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let blocked =
        TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

    member _.Entered = entered.Task
    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())

    override _.Position
        with get () = raise (NotSupportedException())
        and set _ = raise (NotSupportedException())

    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength _ = raise (NotSupportedException())
    override _.Flush() = ()
    override _.Read(_, _, _) = raise (NotSupportedException())
    override _.Write(_, _, _) = raise (NotSupportedException())

    override _.ReadAsync(_: Memory<byte>, _: CancellationToken) =
        entered.TrySetResult() |> ignore
        ValueTask<int>(blocked.Task)

    override _.Dispose _ =
        blocked.TrySetException(ObjectDisposedException "stdin") |> ignore

let tests =
    testList
        "client transports"
        [ testList
              "unit"
              [ testCase "protocol validates identity and fields"
                <| fun () ->
                    Expect.equal
                        (Protocol.decode 1024 "{\"kind\":\"message\",\"id\":\"a\",\"id\":\"b\"}")
                        (Error
                            { id = None
                              session = None
                              text = "$.id is repeated" })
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
                            { id = Some "a"
                              session = None
                              text = "$.extra is not a known field" })
                        "unknown fields are rejected"
                testCaseTask "bad frames drain to the next line without corrupting it"
                <| fun () ->
                    task {
                        use input =
                            new MemoryStream(
                                [| yield! Encoding.UTF8.GetBytes "123456\nok\n"
                                   yield 255uy
                                   yield 10uy
                                   yield! Encoding.UTF8.GetBytes "last" |]
                            )

                        let reader = LineReader(input, 4)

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
                testCase "legacy history identities normalize only at the wire boundary"
                <| fun () ->
                    let packet view record =
                        JsonSerializer.Serialize
                            {| kind = "history"
                               id = "read"
                               session_id = "main"
                               view = view
                               record = record |}

                    for legacy, expected in
                        [ "stream:model:reasoning", "observation:model"
                          "reply:model", "observation:model"
                          "native:opaque", "native:opaque" ] do
                        match Protocol.decode 4096 (packet "record_text" legacy) |> ok with
                        | Request.ReadHistory(_, { view = HistoryReadView.RecordText(record, _, _, _) }) ->
                            Expect.equal
                                record
                                (RecordId.create expected)
                                "legacy decoding is explicit and preserves opaque IDs"
                        | _ -> failtest "expected record read"

                    for malformed in [ "stream"; "stream:"; "reply"; "reply:" ] do
                        Expect.isError
                            (Protocol.decode 4096 (packet "record_text" malformed))
                            "malformed legacy IDs produce a protocol error"

                    for legacy, expected in
                        [ "stream:model:reasoning", "model"
                          "call:model", "model"
                          "native:opaque", "native:opaque" ] do
                        match Protocol.decode 4096 (packet "conversation" legacy) |> ok with
                        | Request.ReadHistory(_, { view = HistoryReadView.Conversation query }) ->
                            Expect.equal
                                query.record
                                (Some(RecordId.create expected))
                                "conversation lookup preserves canonical coordinates"
                        | _ -> failtest "expected conversation read"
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
                        [ HistoryReadView.InputDraft identity
                          HistoryReadView.RecordText(
                              identity,
                              Some "unrelated:display",
                              RecordField.Text,
                              { offset = 0L; maximumBytes = 32 }
                          )
                          HistoryReadView.Conversation
                              { ConversationQuery.empty with
                                  around = Some identity
                                  record = Some identity } ] do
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
                                {| kind = "history"
                                   id = "read"
                                   session_id = "main"
                                   view = "record_text"
                                   record = value |}

                        Expect.isError (Protocol.decode 4096 packet) "invalid source cannot enter backend handling"

                        use page =
                            JsonDocument.Parse(
                                "{\"entries\":["
                                + HistoryResponseFixtures.itemText
                                    "display"
                                    (",\"record\":" + JsonSerializer.Serialize value)
                                + "]}"
                            )

                        Expect.isError
                            (HistoryReply.decode "conversation" page.RootElement)
                            "invalid source cannot enter client state"

                    use page =
                        JsonDocument.Parse("{\"entries\":[" + HistoryResponseFixtures.itemText "display" "" + "]}")

                    match HistoryReply.decode "conversation" page.RootElement |> ok with
                    | HistoryReply.Conversation page ->
                        Expect.isNone page.entries.Head.record "missing provenance stays unavailable"
                    | _ -> failtest "expected conversation page"

                testCase "protocol values keep open names and reject unknown closed names"
                <| fun () ->
                    Expect.equal (JsonSerializer.Serialize CaptureKind.Diff) "\"diff\"" "closed values write their key"

                    Expect.equal
                        (JsonSerializer.Deserialize<CaptureKind> "\"log\"")
                        CaptureKind.Log
                        "closed values read their key"

                    Expect.throwsT<JsonException>
                        (fun () -> JsonSerializer.Deserialize<CaptureKind> "\"bogus\"" |> ignore)
                        "unknown closed name"

                    Expect.throwsT<JsonException>
                        (fun () -> JsonSerializer.Deserialize<ProviderKind> "null" |> ignore)
                        "null closed name"

                    Expect.throwsT<JsonException>
                        (fun () -> JsonSerializer.Deserialize("\"\"", typeof<RecordId>) |> ignore)
                        "empty identity"

                    Expect.throwsT<JsonException>
                        (fun () -> JsonSerializer.Deserialize<ItemKind> "3" |> ignore)
                        "non-text value"

                    Expect.equal
                        (JsonSerializer.Deserialize<ItemKind> "\"later\"")
                        (ItemKind.Other "later")
                        "open values keep unknown names"

                    Expect.equal
                        (JsonSerializer.Deserialize<ItemState> "null")
                        ItemState.None
                        "null reads as empty text"

                    Expect.isError (StrictJson.decode<CaptureKind> "\"bogus\"") "strict decoding reports the value"

                    let modeKeys =
                        FSharpType.GetUnionCases typeof<ApprovalMode>
                        |> Array.map (fun case ->
                            (FSharpValue.MakeUnion(case, [||]) |> nonNull :?> ApprovalMode)
                            |> ApprovalMode.key)
                        |> Array.toList

                    let statusKeys =
                        FSharpType.GetUnionCases typeof<ApprovalStatus>
                        |> Array.map (fun case ->
                            (FSharpValue.MakeUnion(case, [||]) |> nonNull :?> ApprovalStatus)
                            |> ApprovalStatus.key)
                        |> Array.toList

                    Expect.equal
                        (List.sort ApprovalSnapshot.reviewerKeys)
                        (List.sort modeKeys)
                        "reviewer wire keys match Core"

                    Expect.equal
                        (List.sort ApprovalSnapshot.statusKeys)
                        (List.sort statusKeys)
                        "status wire keys match Core"

                    Expect.equal
                        ClientLimits.maxQuestionUtf8Bytes
                        HostExecutionAction.maximumQuestionBytes
                        "question byte limit matches Runtime"

                testCase "capability kinds and activation states retain their wire values"
                <| fun () ->
                    for kind, activation in
                        [ CapabilityKind.Tool, None
                          CapabilityKind.Skill, Some ActivationState.Activated
                          CapabilityKind.Mcp, Some ActivationState.Unavailable
                          CapabilityKind.Other "future", Some(ActivationState.Other "future-state") ] do
                        let entry: CapabilityEntry =
                            { id = "opaque"
                              kind = kind
                              name = "name"
                              description = "description"
                              source = None
                              contract_key = None
                              selected = None
                              available = None
                              activation = activation
                              reason = None
                              shortened = false }

                        let page =
                            { QueryResponseFixtures.capabilities "main" with
                                entries = [ entry ] }

                        let json = HostJson.serializeToElement page

                        Expect.equal
                            ((json.GetProperty("entries")[0]).GetProperty("kind").GetString())
                            kind.key
                            "wire still uses strings"

                        Expect.equal
                            (CapabilityPage.decode json |> ok)
                            page
                            "known and future response values survive decoding"
                testCase "Call categories roundtrip without interpreting tool names"
                <| fun () ->
                    for target in
                        [ CallTargetView.Model
                          CallTargetView.Compaction
                          CallTargetView.Tool "model"
                          CallTargetView.Tool "compact"
                          CallTargetView.Tool "reply"
                          CallTargetView.Unclassified "model" ] do
                        let call: CallSnapshot =
                            { session = "main"
                              call = "call"
                              target = target
                              state = CallRunState.Running
                              sequence = 1L
                              arguments = None
                              result = None
                              summary = None
                              approval = None
                              problem = None }

                        let json = HostJson.serializeToElement call

                        Expect.equal
                            (json.GetProperty("target").GetString())
                            target.name
                            "legacy target remains a string"

                        Expect.equal
                            (JsonSerializer.Deserialize<CallSnapshot>(json) |> nonNull)
                            call
                            "direct notification payload roundtrips"

                        let snapshot =
                            { QueryResponseFixtures.snapshot "main" with
                                history_position = 1L
                                path_position = 0L
                                active_calls = [ call ] }

                        Expect.equal
                            (SessionSnapshot.decode (HostJson.serializeToElement snapshot) |> ok)
                            snapshot
                            "nested snapshot uses the same contract"

                    let legacy =
                        JsonSerializer.Deserialize<CallSnapshot>(
                            """{"session":"main","call":"call","target":"model","state":"running","sequence":1}"""
                        )
                        |> nonNull

                    Expect.equal legacy.target (CallTargetView.Unclassified "model") "missing category remains unknown"

                    Expect.throwsT<JsonException>
                        (fun () ->
                            JsonSerializer.Deserialize<CallSnapshot>(
                                """{"session":"main","call":"call","target":"shell","target_kind":"model","state":"running","sequence":1}"""
                            )
                            |> ignore)
                        "inconsistent category is rejected"
                testCase "snapshot state types preserve wire strings and future values"
                <| fun () ->
                    for runState in [ SessionRunState.Running; SessionRunState.Other "future-state" ] do
                        let snapshot =
                            { QueryResponseFixtures.snapshot "main" with
                                state = runState
                                goal =
                                    Some
                                        { revision = 1L
                                          state = GoalRunState.Waiting
                                          objective = "work"
                                          reason = "input"
                                          evidence = [] }
                                active_calls =
                                    [ { session = "main"
                                        call = "call"
                                        target = (CallTargetView.Tool "shell")
                                        state = CallRunState.Running
                                        sequence = 0L
                                        arguments = None
                                        result = None
                                        summary = None
                                        approval = None
                                        problem = None } ] }

                        let json = HostJson.serializeToElement snapshot
                        Expect.equal (json.GetProperty("state").GetString()) runState.key "wire remains text"

                        Expect.equal
                            (json.GetProperty("goal").GetProperty("state").GetString())
                            "waiting"
                            "goal state remains text"

                        Expect.equal (SessionSnapshot.decode json |> ok) snapshot "decoder retains state identity"

                testCase "history part selectors round trip and reject invalid fields"
                <| fun () ->
                    for field in
                        [ RecordField.Text
                          RecordField.Arguments
                          RecordField.Part 0
                          RecordField.Part 27 ] do
                        let request =
                            Request.ReadHistory(
                                "read",
                                { session = "main"
                                  view =
                                    HistoryReadView.RecordText(
                                        RecordId.create "record",
                                        Some "entry",
                                        field,
                                        { offset = 0L; maximumBytes = 128 }
                                    ) }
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
                                {| kind = "history"
                                   id = "read"
                                   session_id = "main"
                                   view = "record_text"
                                   record = "record"
                                   field = field |}

                        Expect.isError (Protocol.decode 4096 wire) "invalid selector rejected at boundary"

                testCaseTask "client errors preserve fatal store failures and correlate expected refusals"
                <| fun () ->
                    task {
                        let request = Request.Control("request", ControlRequest.Pause "main")
                        let failure = StoreFailure(InvalidOperationException "ledger unavailable")

                        do!
                            (Galatea.TestSupport.throwsTask<StoreFailure>
                                (fun () ->
                                    task {
                                        let! _ =
                                            ClientHandlers.respond
                                                (fun _ _ -> Task.FromException<_>(failure))
                                                request
                                                CancellationToken.None

                                        return ()
                                    })
                                "a storage fault must escape request handling")

                        let! result =
                            ClientHandlers.respond
                                (fun _ _ -> Task.FromResult(Error "invalid request"))
                                request
                                CancellationToken.None

                        Expect.equal
                            result
                            (Notification.Problem
                                { id = Some "request"
                                  session = None
                                  text = "invalid request" })
                            "ordinary refusals keep their request identity"

                        for failure in
                            ([ InvalidOperationException "broken invariant"
                               NullReferenceException "bug"
                               ArgumentException "internal argument bug"
                               JsonException "internal JSON bug"
                               IOException "unexpected internal I/O"
                               OperationCanceledException() ]
                            : exn list) do
                            let! observed =
                                task {
                                    try
                                        let! _ =
                                            ClientHandlers.respond
                                                (fun _ _ -> Task.FromException<_>(failure))
                                                request
                                                CancellationToken.None

                                        return None
                                    with error ->
                                        return Some error
                                }

                            Expect.isTrue
                                (observed |> Option.exists (fun error -> obj.ReferenceEquals(error, failure)))
                                "unexpected failures and cancellation retain their identity"
                    }

                testCaseTask "client admission does not convert a store failure into rejection"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let store = Store.openDirectory root |> ok
                                    (store :> IDisposable).Dispose()

                                    let limits =
                                        { maxParts = 32
                                          maxInlineUtf8Bytes = 65536L
                                          maxReferencedBytes = 1048576L
                                          maxPreviewUtf8Bytes = 1024L }

                                    return
                                        Expect.throwsT<StoreFailure>
                                            (fun () ->
                                                ClientControl.admit
                                                    limits
                                                    store
                                                    Ok
                                                    "control"
                                                    (ControlRequest.Pause "main")
                                                |> ignore)
                                            "the admission boundary preserves fatal storage failures"
                                })

                    }

                testCase "result replacement has no wire control"
                <| fun () ->
                    let raw =
                        """{"kind":"control","id":"old-resolution","session":"main","control":"resolve","call":"call_old","resolution":"returned","text":"claimed success"}"""

                    Expect.isError (Protocol.decode 4096 raw) "original uncertainty cannot be overwritten"
                testCase "control contracts preserve binding intent"
                <| fun () ->
                    let controls =
                        [ ControlRequest.Pause "main"
                          ControlRequest.Resume "main"
                          ControlRequest.Cancel "main"
                          ControlRequest.Close "main"
                          ControlRequest.Compact "main"
                          ControlRequest.WithdrawInput("main", "input-reference")
                          ControlRequest.Rewind("main", "input-reference")
                          ControlRequest.Fork("main", "branch", None)
                          ControlRequest.Fork("main", "branch", Some "input-reference")
                          ControlRequest.Budget("main", 4294967296L)
                          for effort in [ None; Some None; Some(Some "high") ] do
                              ControlRequest.Bind(
                                  "main",
                                  { model = Some "model"
                                    reasoning_effort = effort
                                    workdir = None
                                    tools = Some [] }
                              ) ]

                    for control in controls do
                        let request = Request.Control("control", control)

                        Expect.equal
                            (request |> ClientProtocol.encode |> Protocol.decode 4096 |> ok)
                            request
                            "wire roundtrip preserves meaning"

                    for fields in [ "\"session\":\"main\",\"text\":\"unexpected\""; "\"session\":null" ] do
                        let wire =
                            "{\"kind\":\"control\",\"id\":\"bad\",\"control\":\"pause\"," + fields + "}"

                        Expect.isError (Protocol.decode 4096 wire) "fixed fields are validated at the protocol boundary"

                    for field in [ "\"workdir\":\"/w\""; "\"model\":\"m\""; "\"reasoning_effort\":\"high\"" ] do
                        Expect.isError
                            (Protocol.decode
                                4096
                                ("{\"kind\":\"message\",\"id\":\"m\",\"session_id\":\"s\",\"text\":\"x\","
                                 + field
                                 + "}"))
                            "creation-only fields are refused for an existing Session"

                    Expect.isError
                        (Protocol.decode 4096 """{"kind":"history","id":"r","session_id":"s","view":"conversations"}""")
                        "an unknown history view is refused instead of becoming a recall query"


                testCase "history read contracts retain large offsets and reject malformed ranges"
                <| fun () ->
                    let wire =
                        """{"kind":"history","id":"read","view":"content_bytes","session_id":"session","digest":"digest","offset":4294967296,"maximum_bytes":4096}"""

                    let decoded = Protocol.decode 4096 wire |> ok

                    match decoded with
                    | Request.ReadHistory(_,
                                          { session = session
                                            view = HistoryReadView.ContentBytes(digest, range) }) ->
                        Expect.equal
                            (session, digest, range.offset, range.maximumBytes)
                            ("session", "digest", 4294967296L, 4096)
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

                    Expect.isError (Protocol.decode 4096 (wire.Replace("4096}", "16385}"))) "oversized read rejected"

                testCaseTask "model start history projects only inputs reserved by the dispatched request"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok

                                    let limits =
                                        { maxParts = 32
                                          maxInlineUtf8Bytes = 65536L
                                          maxReferencedBytes = 1048576L
                                          maxPreviewUtf8Bytes = 1024L }

                                    let body value = Content.text limits value |> ok

                                    let binding =
                                        { model = "test"
                                          dialect = "test"
                                          reasoningEffort = None
                                          workingDirectory = root
                                          tools = Set.empty }

                                    let admit id =
                                        store.AdmitMessage(
                                            limits,
                                            { requestId = id
                                              selector = "main"
                                              requestedWorkdir = None
                                              binding = binding
                                              content = body id }
                                        )
                                        |> ok

                                    let first = admit "first"
                                    let second = admit "second"

                                    let input =
                                        store.PendingInputs first.session
                                        |> ok
                                        |> List.find (fun input -> input.id = first.entry)

                                    let _, model =
                                        store.BeginModelStep(
                                            { facts =
                                                { session = first.session
                                                  purpose = ModelPurpose.Respond
                                                  imageDetailPolicy = ImageDetailPolicy.PerImage
                                                  binding = binding
                                                  prefix = body "instructions"
                                                  prefixDigest = "prefix"
                                                  tools = []
                                                  inputs = [ first.entry ] }
                                              conversation = Transcript.appendInputs [] [ input ]
                                              envelopes = [] },
                                            Instant 1L
                                        )
                                        |> ok

                                    let page =
                                        store.ConversationPage(
                                            first.session,
                                            None,
                                            None,
                                            None,
                                            None,
                                            20,
                                            after = second.position
                                        )
                                        |> ok

                                    let item =
                                        page.entries
                                        |> List.find (fun record ->
                                            record.kind = ConversationKind.Call && record.id = CallId.toText model.id)
                                        |> ClientProjection.conversation first.session

                                    let included = item.metadata.Value.included_inputs.Value

                                    Expect.equal
                                        included
                                        [ EntryId.toText first.entry ]
                                        "running model exposes the exact dispatched prefix"

                                    return
                                        Expect.equal
                                            item.kind
                                            ItemKind.Model
                                            "the live call supplies incremental evidence before completion"
                                })

                    }
                testCaseTask "editable input reads retain exact text and attachments across a fork"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok

                                    let limits =
                                        { maxParts = 32
                                          maxInlineUtf8Bytes = 65536L
                                          maxReferencedBytes = 1048576L
                                          maxPreviewUtf8Bytes = 1024L }

                                    let binding =
                                        { model = "test"
                                          dialect = "test"
                                          reasoningEffort = None
                                          workingDirectory = root
                                          tools = Set.empty }

                                    let original = String.replicate 8000 "原文"
                                    let bytes = [| 0uy; 1uy; 255uy |]

                                    let reference =
                                        store.RetainContent(limits.maxReferencedBytes, "image/png", None, bytes) |> ok

                                    let body =
                                        AgentContent.tryCreate
                                            limits
                                            [ ContentPart.Text(ExactText.tryCreate 65536L original |> ok)
                                              ContentPart.Media reference ]
                                        |> ok

                                    let receipt =
                                        store.AdmitMessage(
                                            limits,
                                            { requestId = "original"
                                              selector = "main"
                                              requestedWorkdir = None
                                              binding = binding
                                              content = body }
                                        )
                                        |> ok

                                    let input = store.PendingInputs receipt.session |> ok |> List.exactlyOne

                                    store.BeginModelStep(
                                        { facts =
                                            { session = receipt.session
                                              purpose = ModelPurpose.Respond
                                              imageDetailPolicy = ImageDetailPolicy.PerImage
                                              binding = binding
                                              prefix = Content.text limits "instructions" |> ok
                                              prefixDigest = "prefix"
                                              tools = []
                                              inputs = [ input.id ] }
                                          conversation = Transcript.appendInputs [] [ input ]
                                          envelopes = [] },
                                        Instant 1L
                                    )
                                    |> ok
                                    |> ignore

                                    let read session =
                                        ClientHistory.read
                                            store
                                            (ToolAdapter.summarizer [])
                                            { session = SessionId.toText session
                                              view =
                                                HistoryReadView.InputDraft(RecordId.create (EntryId.toText input.id)) }
                                        |> ok

                                    let! draft =
                                        task {
                                            let awaited1 = read receipt.session

                                            match awaited1 with
                                            | HistoryReply.InputDraft draft -> return draft
                                            | _ -> return failtest "expected draft"
                                        }

                                    Expect.equal draft.text original "preview limit cannot truncate editable input"
                                    let attachment = draft.references |> List.exactlyOne

                                    Expect.equal
                                        attachment.digest
                                        (ExactContentRef.digest reference |> ContentDigest.toText)
                                        "original bytes are reused"

                                    Expect.equal
                                        (store.RedeemCaptures(Some receipt.session, root, [ attachment.token ]) |> ok)
                                        [ attachment.digest ]
                                        "capture is usable in the same Session"

                                    let wire =
                                        Notification.History("draft-read", HistoryReply.InputDraft draft)
                                        |> Protocol.encode

                                    match ClientProtocol.decode 1048576 wire |> ok with
                                    | Notification.History(_, HistoryReply.InputDraft restored) ->
                                        Expect.equal restored draft "structured draft round trips"
                                    | _ -> failtest "expected draft response"

                                    let page =
                                        store.ConversationPage(receipt.session, None, None, None, None, 32) |> ok

                                    Expect.isTrue
                                        (page.entries |> List.find (fun item -> item.id = EntryId.toText input.id))
                                            .startsTurn
                                        "picker boundary comes from the stored path"

                                    let fork =
                                        store.ApplyControl(
                                            limits,
                                            receipt.session,
                                            "fork-request",
                                            InputSource.User,
                                            SessionControl.Fork("alternative", None),
                                            Instant 2L
                                        )
                                        |> ok

                                    let! forkDraft =
                                        task {
                                            let awaited3 = read fork.session

                                            match awaited3 with
                                            | HistoryReply.InputDraft draft -> return draft
                                            | _ -> return failtest "expected inherited draft"
                                        }

                                    Expect.equal forkDraft.text original "shared parent inputs can be edited"

                                    let inherited =
                                        store.ConversationRecord(EntryId.toText input.id, session = fork.session) |> ok

                                    Expect.isTrue
                                        (inherited |> Option.exists _.startsTurn)
                                        "exact reads use the fork's selected path too"

                                    let token = forkDraft.references.Head.token

                                    Expect.isError
                                        (store.RedeemCaptures(Some receipt.session, root, [ token ]))
                                        "capture does not cross Session targets"

                                    Expect.isOk
                                        (store.RedeemCaptures(Some fork.session, root, [ token ]))
                                        "capture belongs to the fork"

                                    File.Delete(Path.Combine(root, "content", attachment.digest))

                                    return
                                        Expect.isError
                                            (ClientHistory.read
                                                store
                                                (ToolAdapter.summarizer [])
                                                { session = SessionId.toText fork.session
                                                  view =
                                                    HistoryReadView.InputDraft(
                                                        RecordId.create (EntryId.toText input.id)
                                                    ) })
                                            "missing attachment refuses preparation before a rewind"
                                })

                    }
                testCase "typed control history remains visible without becoming message content"
                <| fun () ->
                    let session = SessionId.derive [ "control" ] |> ok
                    let identity = EntryId.derive [ "pause" ] |> ok

                    let record =
                        { id = identity
                          session = session
                          position = 4L
                          source = InputSource.User
                          operation = SessionControl.Pause }

                    let item =
                        ClientProjection.conversation
                            session
                            { kind = ConversationKind.Control
                              id = EntryId.toText identity
                              position = 4L
                              recordedAt = 4L
                              purpose = None
                              approval = None
                              startsTurn = false
                              inputState = None
                              includedInputs = []
                              call = None
                              payload = ConversationPayload.Control record }

                    Expect.equal item.kind ItemKind.Control "history uses a distinct control item"
                    Expect.equal item.text (Some "Pause") "the operation is readable"
                    Expect.equal item.availability ContentAvailability.Exact "structured history is available"
                    Expect.isEmpty item.parts "the command is not message content"
                testCase "context refusals stay in their Session across delivery and history reload"
                <| fun () ->
                    let session = SessionId.derive [ "refusal" ] |> ok
                    let sessionId = SessionId.toText session

                    let notice: Input =
                        { id = EntryId.derive [ "refusal" ] |> ok
                          session = session
                          position = 7L
                          source = InputSource.Runtime "context"
                          kind = InputKind.Notice
                          content =
                            Content.resultText "Input large was refused because it cannot fit the context window." }

                    let notification = ClientProjection.notice notice

                    let wire =
                        Protocol.encode notification
                        |> ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes
                        |> ok

                    Expect.equal wire notification "wire retains Session and durable input identity"

                    let receive event state =
                        (ClientTransition.update 120 40) (ClientEvent.Received event) state |> fst

                    let initial =
                        { ClientState.create "/project" "other" with
                            connected = true }

                    let ready =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    sessionId,
                                    { ClientState.conversation initial with
                                        session = Some sessionId }
                                ) }

                    let delivered =
                        ready
                        |> receive wire
                        |> receive wire
                        |> receive (
                            Notification.Problem
                                { id = None
                                  session = None
                                  text = "An unrelated failure" }
                        )

                    let entry =
                        delivered.conversations[sessionId].items |> Map.toList |> List.exactlyOne |> snd

                    Expect.equal delivered.selected "other" "background notice does not change navigation"

                    Expect.isEmpty
                        delivered.conversations["other"].items
                        "notice does not leak into the selected conversation"

                    Expect.equal entry.kind ItemKind.Control "administrative text is not an assistant reply"

                    Expect.equal
                        entry.record
                        (Some(RecordId.create (EntryId.toText notice.id)))
                        "actions address the retained input"

                    Expect.equal entry.recordPosition (Some notice.position) "live ordering uses the retained position"

                    Expect.equal
                        entry.text
                        (Content.preview notice.content)
                        "unrelated errors do not replace the notice"

                    let retained =
                        ClientProjection.conversation
                            session
                            { kind = ConversationKind.Input
                              id = EntryId.toText notice.id
                              position = notice.position
                              recordedAt = 1L
                              purpose = None
                              approval = None
                              startsTurn = false
                              inputState = None
                              includedInputs = []
                              call = None
                              payload = ConversationPayload.Input notice }

                    let command =
                        { retained with
                            id = "input:pause"
                            record = Some(RecordId.create "pause")
                            source = Some "principal"
                            text = Some "pause" }

                    let page =
                        HostJson.serializeToElement
                            {| entries = [ retained; command ]
                               cursor = (None: string option) |}

                    // Exercise both a live client and a fresh client that missed the event.
                    for state in [ delivered; ready ] do
                        let loading, effects =
                            (ClientTransition.update 120 40)
                                (ClientEvent.Act(ClientAction.LoadHistory(None, None)))
                                { state with selected = sessionId }

                        let request =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send request -> Some request
                                | _ -> None)

                        let loaded =
                            loading
                            |> receive (HistoryResponseFixtures.notification (Request.id request, page))
                            |> receive wire

                        let entry =
                            loaded.conversations[sessionId].items |> Map.toList |> List.exactlyOne |> snd

                        Expect.equal entry.id retained.id "live and retained notices share one display identity"

                        Expect.equal
                            entry.availability
                            (Some ContentAvailability.Exact)
                            "late events cannot downgrade retained content"

                        Expect.equal
                            entry.text
                            (Content.preview notice.content)
                            "reconnection restores the refusal without replay"

                testCase "committed root text preserves bounded parts ordering and duplicate identity"
                <| fun () ->
                    let session = SessionId.derive [ "reply" ] |> ok
                    let turn = CallId.derive [ "reply" ] |> ok

                    let observation: CallObservation =
                        { id = CallId.derive [ "reply" ] |> ok
                          position = 7L

                          startedAt = Some(Instant 0L)
                          request = None
                          completion =
                            Some
                                { at = Instant 1L
                                  outcome = CallOutcome.Returned(InvocationOutput.Tool None) }
                          usage = ModelUsage.unknown }

                    let texts = [ for index in 0..11 -> string index + String.replicate 60000 "\"" ]

                    let notifications =
                        texts
                        |> List.map Content.resultText
                        |> Galatea.App.ClientProjection.replies session observation

                    for notification in notifications do
                        Expect.isLessThan
                            (Protocol.encode notification |> Encoding.UTF8.GetByteCount)
                            ClientLimits.maxObjectUtf8Bytes
                            "each part fits the wire limit"

                    let state =
                        (ClientState.create "/project" (SessionId.toText session),
                         List.rev notifications @ notifications)
                        ||> List.fold (fun state notification ->
                            (ClientTransition.update 120 40) (ClientEvent.Received notification) state
                            |> fst)

                    let entry =
                        (ClientState.conversation state).items |> Map.toList |> List.exactlyOne |> snd

                    Expect.equal
                        (ClientText.materialize entry.textContent)
                        (String.concat "" texts)
                        "part order is numeric and duplicate delivery does not append text"

                    Expect.equal entry.call (Some(CallId.toText turn)) "client actions address the durable model Call"

                testCase "retained tool text resolves both detailed and conversation identities"
                <| fun () ->
                    let session = SessionId.derive [ "history-alias" ] |> ok

                    let call: Call =
                        { id = CallId.derive [ "history-alias" ] |> ok
                          session = session
                          position = 1L
                          parent = None
                          target =
                            CallTarget.Tool(
                                { name = "read"
                                  arguments = ExactText.tryCreate 32L "{}" |> ok },
                                None
                            )
                          binding =
                            { model = "test"
                              dialect = "test"
                              reasoningEffort = None
                              workingDirectory = "/project"
                              tools = set [ "read" ] }
                          resources = CallResources.execution None }

                    let limits =
                        { maxParts = 8
                          maxInlineUtf8Bytes = 1024L
                          maxReferencedBytes = 1024L
                          maxPreviewUtf8Bytes = 1024L }

                    let content = Content.text limits "完整结果 😀" |> ok

                    let observation: CallObservation =
                        { id = CallId.derive [ "history-alias" ] |> ok
                          position = 2L

                          startedAt = Some(Instant 0L)
                          request = None
                          completion =
                            Some
                                { at = Instant 1L
                                  outcome = CallOutcome.Returned(InvocationOutput.Tool(Some content)) }
                          usage = ModelUsage.unknown }

                    let record =
                        { kind = ConversationKind.Observation
                          id = CallId.toText observation.id
                          position = 2L
                          recordedAt = 1L
                          purpose = None
                          approval = None
                          startsTurn = false
                          inputState = None
                          includedInputs = []
                          call = Some call
                          payload = ConversationPayload.CallObservation observation }

                    let detailedId = "observation:" + record.id
                    let conversationId = "call:" + CallId.toText call.id

                    for identity, expected in
                        [ None, detailedId
                          Some detailedId, detailedId
                          Some conversationId, conversationId ] do
                        let item =
                            Galatea.App.ClientProjection.conversationEntry
                                (ToolAdapter.summarizer [])
                                session
                                identity
                                record
                            |> Option.get

                        Expect.equal item.id expected "requested identity is retained"
                        Expect.equal item.text (Some "完整结果 😀") "exact tool result is retained"
                        Expect.equal item.part_count 1 "part count matches retained source"
                        Expect.equal item.parts.Head.text item.text "part text matches source"

                    Expect.isNone
                        (Galatea.App.ClientProjection.conversationEntry
                            (ToolAdapter.summarizer [])
                            session
                            (Some "missing")
                            record)
                        "unknown identity cannot select another record"

                testCase "history requests use typed views and reject the removed recall operation"
                <| fun () ->
                    let query: HistoryRead =
                        { session = "session-id"
                          view =
                            HistoryReadView.Conversation
                                { query = Some "中文"
                                  around = None
                                  record = None
                                  cursor = None
                                  after = None
                                  through = Some 9L
                                  pageSize = 8 } }

                    let request = Request.ReadHistory("current", query)
                    let wire = ClientProtocol.encode request
                    Expect.equal (Protocol.decode 4096 wire |> ok) request "typed query round trips"

                    for invalid in
                        [ """{"kind":"recall","id":"old","session":"main"}"""
                          """{"kind":"history","id":"old","session_id":"s"}"""
                          """{"kind":"history","id":"old","session_id":"s","view":"conversation","max_bytes":12}"""
                          """{"kind":"history","id":"old","session_id":"s","view":"conversation","page_size":33}"""
                          """{"kind":"history","id":"old","session_id":"s","session":"main","view":"conversation"}""" ] do
                        match Protocol.decode 4096 invalid with
                        | Error error -> Expect.equal error.id (Some "old") "rejection retains request identity"
                        | Ok _ -> failtest "Removed or malformed history request was accepted."

                testCase "provider kind failures agree across parser configuration editor and wire"
                <| fun () ->
                    let draft: ConfigurationDraft =
                        { version = "version"
                          fields = Set.singleton SettingField.Kind
                          selectedField = None }

                    for value in [ "unknown"; "STUB" ] do
                        let error = "Unknown model dialect."
                        Expect.equal (ProviderKind.tryParse value) (Error error) "parser returns a refusal"

                        Expect.equal
                            (Config.parse (JsonSerializer.Serialize {| model = {| kind = value |} |})
                             |> Result.map ignore)
                            (Error "$.model.kind must be a known model dialect.")
                            "configuration names the member and the requirement"

                        Expect.equal
                            (ConfigurationDraft.request (Map.ofList [ SettingField.Kind, value ]) draft)
                            (Error error)
                            "editor retains the diagnostic"

                        let wire =
                            JsonSerializer.Serialize
                                {| kind = "settings"
                                   id = "invalid-kind"
                                   operation = "set_defaults"
                                   expected_version = "version"
                                   values = {| kind = value |} |}

                        match Protocol.decode 4096 wire with
                        | Error problem ->
                            Expect.equal problem.id (Some "invalid-kind") "wire refusal remains correlated"

                            Expect.equal
                                problem.text
                                "$.values.kind must be a known model dialect."
                                "wire names the member and the requirement"
                        | Ok _ -> failtest "Unknown provider was accepted"

                    Expect.equal
                        (ConfigurationDraft.request (Map.ofList [ SettingField.Kind, "" ]) draft)
                        (Ok(SettingsRequest.SetDefaults("version", [ SettingEdit.Kind None ])))
                        "empty editor still clears the setting"

                testCase "nested capture encoding preserves escaped text and encoded source limits"
                <| fun () ->
                    let text = "中文🙂\"\n<selection>"

                    let source =
                        { kind = CaptureKind.Text
                          id = text
                          version = None
                          path = None
                          baseVersion = None
                          target = None
                          rangeStart = None
                          rangeEnd = None }

                    let request =
                        Request.Workspace(
                            "capture",
                            { target = WorkspaceTarget.Session "s"
                              action = WorkspaceAction.CaptureText(text, source) }
                        )

                    let captured =
                        { WorkspaceResponseFixtures.captured "token" "/capture" text with
                            origin = CaptureOrigin.Text source }

                    let reply = Notification.Workspace("capture", WorkspaceReply.Capture captured)

                    for _ in 1..2 do
                        Expect.equal
                            (ClientProtocol.encode request |> Protocol.decode 16384 |> ok)
                            request
                            "nested source survives repeated request encoding"

                        Expect.equal
                            (Protocol.encode reply |> ClientProtocol.decode 16384 |> ok)
                            reply
                            "nested source survives repeated reply encoding"

                    Expect.isError
                        (CaptureSource.validate
                            { source with
                                path = Some(String.replicate 800 "\u0001") })
                        "escaped provenance is bounded by encoded bytes"

                testCase "fixed operations decode to the same types used by handlers"
                <| fun () ->
                    let directory = Path.GetFullPath "."

                    let source =
                        { kind = CaptureKind.Text
                          id = "selection"
                          version = None
                          path = None
                          baseVersion = None
                          target = None
                          rangeStart = None
                          rangeEnd = None }

                    let actions =
                        [ WorkspaceAction.List(".", None, 128, false)
                          WorkspaceAction.Search(".", "needle", WorkspaceSearchMode.Text, None, 50)
                          WorkspaceAction.Preview("file", PreviewPosition.Line 7, 4096)
                          WorkspaceAction.Preview("file", PreviewPosition.Offset 2147483648L, 4096)
                          WorkspaceAction.GitStatus(".", Some "cursor", 50)
                          WorkspaceAction.GitDiff("file", true, 9L, 4096, Some "version")
                          WorkspaceAction.Mkdir "new"
                          WorkspaceAction.CaptureFile("file", 4L, Some 100, Some "version")
                          WorkspaceAction.CaptureText("selected", source) ]

                    for target in [ WorkspaceTarget.Directory directory; WorkspaceTarget.Session "selected" ] do
                        for action in actions do
                            let original = Request.Workspace("operation", { target = target; action = action })
                            let wire = ClientProtocol.encode original

                            match Protocol.decode 4096 wire |> ok with
                            | Request.Workspace(id, actual) ->
                                Expect.equal id "operation" "request identity retained"

                                Expect.equal
                                    actual
                                    { target = target; action = action }
                                    "typed arguments survive transport"

                                Expect.equal
                                    (ClientProtocol.encode (Request.Workspace(id, actual)))
                                    wire
                                    "encoding is stable"
                            | _ -> failtest "Expected a typed workspace request."

                    for kind, field in [ "workspace", "operation"; "settings", "operation"; "control", "control" ] do
                        for value in [ "\"unknown\""; "null"; "7" ] do
                            let wire = sprintf "{\"id\":\"invalid\",\"kind\":\"%s\",\"%s\":%s}" kind field value

                            match Protocol.decode 4096 wire with
                            | Error error ->
                                Expect.equal error.id (Some "invalid") "operation errors retain their request identity"
                            | Ok _ -> failtest "Invalid operation was accepted."

                testCase "goal requests retain typed definitions and mandatory revision conditions"
                <| fun () ->
                    for definition in [ None; Some({ objective = "task" }: GoalDefinitionRequest) ] do
                        let goal =
                            { session = "main"
                              expected_revision = 7L
                              definition = definition }

                        let request = Request.Control("goal", ControlRequest.Goal goal)
                        let decoded = request |> ClientProtocol.encode |> Protocol.decode 4096 |> ok
                        Expect.equal decoded request "goal roundtrip preserves its precondition and full definition"

                    for revision in
                        [ ""
                          ",\"expected_revision\":null"
                          ",\"expected_revision\":-1"
                          ",\"expected_revision\":1.5" ] do
                        let wire =
                            "{\"kind\":\"control\",\"id\":\"goal\",\"control\":\"goal\",\"session\":\"main\",\"objective\":\"task\""
                            + revision
                            + "}"

                        Expect.isError (Protocol.decode 4096 wire) "missing or invalid revision is refused"

                testCase "workspace decoding rejects ambiguous targets and invalid operation fields"
                <| fun () ->
                    let directory = JsonSerializer.Serialize(Path.GetFullPath ".")

                    let prefix operation =
                        "{\"kind\":\"workspace\",\"id\":\"invalid\",\"operation\":\""
                        + operation
                        + "\","

                    let target = "\"workdir\":" + directory

                    let invalid =
                        [ prefix "list" + "\"path\":\".\"}"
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
                          + ",\"text\":\"b\",\"source\":{\"kind\":\"diff\",\"id\":\"x\"}}" ]

                    Expect.isError
                        (Protocol.decode 4096 (prefix "list" + target + ",\"path\":\"a\",\"path\":\"b\"}"))
                        "duplicate envelope fields are refused before trusting identity"

                    for wire in invalid do
                        match Protocol.decode 4096 wire with
                        | Error error -> Expect.equal error.id (Some "invalid") "failure retains request identity"
                        | Ok _ -> failtestf "Malformed request accepted: %s" wire

                testCase "goal controls reject obsolete completion requirements and deadlines"
                <| fun () ->
                    for field in [ "\"requirements\":[]"; "\"deadline\":\"2026-12-01T00:00:00Z\"" ] do
                        let wire =
                            """{"kind":"control","id":"goal","control":"goal","session":"main","expected_revision":0,"objective":"task","""
                            + field
                            + "}"

                        Expect.isError (Protocol.decode 4096 wire) "unsupported Goal fields are refused before mutation"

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

                        Expect.isError (Protocol.decode 4096 wire) "invalid wire fields are rejected at the boundary"

                testCaseTask "stopping stdio wakes an uncancellable read and retains final output"
                <| fun () ->
                    task {
                        use input = new UncancellableInput()
                        use output = new StringWriter()
                        use stop = new CancellationTokenSource()
                        use transport = BackendFixture.stdio input output CancellationToken.None

                        let running =
                            transport.Run(
                                { failed = ignore
                                  waitForCompletion = fun _ _ -> Task.FromResult(Ok())
                                  snapshots = fun () -> []
                                  request = fun _ -> failtest "No complete input is supplied." },
                                stop.Token
                            )

                        do! input.Entered.WaitAsync(TimeSpan.FromSeconds 2.)
                        stop.Cancel()

                        try
                            let! _ = running.WaitAsync(TimeSpan.FromSeconds 2.)
                            failtest "stdio should observe its Run cancellation"
                        with :? OperationCanceledException as failure ->
                            Expect.equal
                                failure.CancellationToken
                                stop.Token
                                "read cancellation is attributed to this transport Run"

                        transport.Publish(
                            Notification.Problem
                                { id = None
                                  session = None
                                  text = "final drainage notice" }
                        )

                        do! transport.Complete().WaitAsync(TimeSpan.FromSeconds 2.)

                        match ClientProtocol.decode 4096 (output.ToString().Trim()) with
                        | Ok(Notification.Problem problem) ->
                            Expect.equal
                                problem.text
                                "final drainage notice"
                                "final scheduler notifications still drain"
                        | other -> failtestf "expected final output after input stop: %A" other
                    }

                testCase "message targets and first binding survive client codec round-trip"
                <| fun () ->
                    let raw =
                        """{"kind":"message","id":"one","session_id":"session-123","text":"context","context_only":true,"capture":{"command":"printf hi","exit_code":0},"captures":["token"]}"""

                    let request = Protocol.decode 1_048_576 raw |> ok
                    let again = ClientProtocol.encode request |> Protocol.decode 1_048_576 |> ok

                    match again with
                    | Request.Message message ->
                        Expect.equal (Message.selector message) None "no selector is inferred from a Session ID"
                        Expect.equal (Message.sessionId message) (Some "session-123") "explicit target survives"
                        Expect.isTrue message.context_only "context-only flag survives"
                        Expect.equal message.captures [ "token" ] "capture tokens survive"
                    | _ -> failtest "expected message"

                    Expect.isError
                        (Protocol.decode
                            1_048_576
                            """{"kind":"message","id":"two","session":"root","session_id":"child","text":"x"}""")
                        "mutually exclusive targets are enforced"

                testCase "host launch mode is explicit and strictly decoded"
                <| fun () ->
                    for mode in [ HostMode.Standalone; HostMode.Shared ] do
                        let value =
                            Notification.Host
                                { instance = "host-instance"
                                  mode = mode }

                        let decoded = Protocol.encode value |> ClientProtocol.decode 4096 |> ok
                        Expect.equal decoded value "the transport preserves ownership mode"
                        Expect.isNone (Response.key decoded) "host metadata cannot acknowledge a request"

                    for raw in
                        [ """{"kind":"host","instance":"a","mode":"shared","protocol_version":1}"""
                          """{"kind":"host","instance":"a","mode":"shared","protocol_version":2}"""
                          """{"kind":"host","instance":"a","mode":"shared","protocol_version":99}"""
                          """{"kind":"host","instance":"a"}"""
                          """{"kind":"host","instance":"a","mode":"other","protocol_version":5}"""
                          """{"kind":"host","instance":" ","mode":"shared","protocol_version":5}"""
                          """{"kind":"host","instance":"a","mode":"shared","mode":"standalone","protocol_version":1}"""
                          """{"kind":"host","instance":"a","mode":"shared","extra":true,"protocol_version":1}""" ] do
                        Expect.isError (ClientProtocol.decode 4096 raw) "invalid mode metadata is not guessed"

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
                        [ """{"kind":"quit_agent","id":"x","session_id":"s"}"""
                          """{"kind":"quit_agent","id":""}"""
                          """{"kind":"quit_agent","id":"x","id":"y"}""" ] do
                        Expect.isError
                            (Protocol.decode 4096 raw)
                            "host action has no Session target or ambiguous identity"

                    Expect.isError
                        (ClientProtocol.decode 4096 """{"kind":"quitting","id":"x","complete":true}""")
                        "receipt never claims completed cleanup"

                testCase "history budget state crosses the codec without request correlation"
                <| fun () ->
                    for retained in [ None; Some 0L; Some Int64.MaxValue ] do
                        let notification = Notification.HistoryLimit retained
                        let encoded = Protocol.encode notification
                        let decoded = ClientProtocol.decode 4096 encoded |> ok
                        Expect.equal decoded notification "current and cleared budget state survive"
                        Expect.isNone (Response.key decoded) "budget state cannot complete a request"

                        use document = JsonDocument.Parse encoded

                        Expect.equal
                            (fst (document.RootElement.TryGetProperty "retained_bytes"))
                            retained.IsSome
                            "cleared state omits the member"

                    for field in
                        [ ",\"retained_bytes\":null"
                          ",\"retained_bytes\":-1"
                          ",\"retained_bytes\":\"12\""
                          ",\"retained_bytes\":1.5" ] do
                        Expect.isError
                            (ClientProtocol.decode 4096 ("{\"kind\":\"history_limit\"" + field + "}"))
                            "malformed budget state is rejected"

                testCase "typed query notifications cross the client codec"
                <| fun () ->
                    let entry: Galatea.Protocol.SessionListEntry =
                        { snapshot = QueryResponseFixtures.snapshot "s"
                          activity = "Idle"
                          priority = 2L
                          last_activity = 0L }

                    for value in
                        [ Notification.Sessions(
                              "query-id",
                              { entries = [ entry ]
                                cursor = Some "next" }
                          )
                          Notification.Session
                              { entry.snapshot with
                                  context =
                                      { estimated_tokens = None
                                        window_tokens = 0L } }
                          Notification.Capabilities("query-id", QueryResponseFixtures.capabilities "s")
                          Notification.Renamed("query-id", "s") ] do
                        Expect.equal
                            (Protocol.encode value |> ClientProtocol.decode 1_048_576 |> ok)
                            value
                            "typed result survives transport"

                testCase "malformed query replies retain the request identity"
                <| fun () ->
                    let entry: Galatea.Protocol.SessionListEntry =
                        { snapshot = QueryResponseFixtures.snapshot "s"
                          activity = "Idle"
                          priority = 2L
                          last_activity = 0L }

                    let page entries =
                        (SessionPage.encode { entries = entries; cursor = None }).ToJsonString()

                    let payload = page [ entry ]

                    let cycle =
                        { entry with
                            snapshot =
                                { entry.snapshot with
                                    parent = Some "s" } }

                    for kind, body in
                        [ "sessions", page [ entry; entry ]
                          "sessions", page [ cycle ]
                          "sessions", page [ { entry with priority = -1L } ]
                          "sessions", payload.Replace("\"history_position\":0,", "")
                          "sessions", payload.Replace("\"blocked_calls\":[]", "\"blocked_calls\":null")
                          "sessions", payload.Replace("\"window_tokens\":1000", "\"window_tokens\":null")
                          "sessions", "{\"entries\":null}"
                          "settings", "{\"entries\":[]}"
                          "renamed", "{\"session\":null}"
                          "renamed", "{\"session\":\"s\",\"session\":\"other\"}" ] do
                        let wire =
                            "{\"kind\":\"" + kind + "\",\"id\":\"request-id\",\"items\":" + body + "}"

                        match ClientProtocol.decode 1_048_576 wire |> ok with
                        | Notification.Problem problem ->
                            Expect.equal problem.id (Some "request-id") "invalid payload remains correlated"
                        | reply -> failtestf "malformed %s response accepted: %A" kind reply

                testCase "rename receipts must identify the requested Session"
                <| fun () ->
                    let request =
                        Request.Rename(
                            "rename",
                            { session_id = "wanted"
                              title = "Title" }
                        )

                    Expect.isFalse
                        (Response.matches request (Notification.Renamed("rename", "other")))
                        "another Session cannot acknowledge this rename"

                    Expect.isTrue
                        (Response.matches request (Notification.Renamed("rename", "wanted")))
                        "matching target acknowledges rename"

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
                        let payload = WorkspaceReply.Mkdir(String.replicate 1_100_000 "x", false)
                        writer.Send(NotificationLine.encode (Notification.Workspace("large-query", payload)))
                        do! writer.Complete()
                        let line = output.ToString().Trim()
                        Expect.isLessThan (Encoding.UTF8.GetByteCount line) 1_048_576 "fallback fits the client decoder"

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
                                    blocked.Task.WaitAsync(cancellation) }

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
                                { id = None
                                  session = None
                                  text = String.replicate 700 "x" }

                        writer.Send(NotificationLine.encode notification)
                        do! entered.Task.WaitAsync(TimeSpan.FromSeconds 2.)
                        writer.Send(NotificationLine.encode notification)
                        Expect.equal closed 1 "in-flight bytes count against the bounded queue"
                        Expect.isTrue writer.Cancellation.IsCancellationRequested "blocked connection is disconnected"
                        do! writer.Complete().WaitAsync(TimeSpan.FromSeconds 2.)
                    } ]
          testList
              "integration"
              [ testCaseTask "exact sessions query reads archived metadata without creating work"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let directory = Path.Combine(root, "data")
                                    let path = Path.Combine(directory, "backend.json")
                                    use stop = new CancellationTokenSource()
                                    let server = AgentHost.serve directory stop.Token

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do! waitBackend server path
                                                    let! awaited23 = connect path
                                                    use stream = awaited23
                                                    let reader = LineReader(stream, 16_777_216)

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

                                                    do! control "pause-archived" "pause" ""

                                                    do!
                                                        control
                                                            "goal-archived"
                                                            "goal"
                                                            ",\"expected_revision\":0,\"objective\":\"Finish retained work\""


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

                                                            return awaited32 |> fun item -> item.GetProperty("items")
                                                        }

                                                    let! awaited33 = lookup "without-ended" false

                                                    Expect.equal
                                                        ((awaited33).GetProperty("entries").GetArrayLength())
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

                                                    let snapshot = entries[0]

                                                    Expect.equal
                                                        (snapshot.GetProperty("session").GetString())
                                                        session
                                                        "identity is exact"

                                                    Expect.equal
                                                        (snapshot.GetProperty("state").GetString())
                                                        "ended"
                                                        "ended state survives"

                                                    Expect.equal
                                                        (snapshot
                                                            .GetProperty("binding")
                                                            .GetProperty("workdir")
                                                            .GetString())
                                                        root
                                                        "retained binding determines the directory"

                                                    Expect.equal
                                                        (snapshot.GetProperty("budget_limit").GetInt64())
                                                        1200L
                                                        "retained budget is available"

                                                    Expect.equal
                                                        (snapshot
                                                            .GetProperty("goal")
                                                            .GetProperty("objective")
                                                            .GetString())
                                                        "Finish retained work"
                                                        "retained goal is available"

                                                    Expect.equal
                                                        (snapshot
                                                            .GetProperty("binding")
                                                            .GetProperty("tools")
                                                            .ValueKind)
                                                        JsonValueKind.Array
                                                        "retained tool binding is available"

                                                    let! malformed =
                                                        sendAndReceive
                                                            "bad-id"
                                                            "{\"kind\":\"sessions\",\"id\":\"bad-id\",\"session_id\":\"invalid\",\"include_ended\":true}"
                                                            "problem"


                                                    return
                                                        Expect.equal
                                                            (requestId malformed)
                                                            (Some "bad-id")
                                                            "invalid ID failure is correlated"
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
                                    let path = Path.Combine(directory, "backend.json")
                                    use stop = new CancellationTokenSource()
                                    let server = AgentHost.serve directory stop.Token

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do! waitBackend server path

                                                    if not (OperatingSystem.IsWindows()) then
                                                        Expect.equal
                                                            (File.GetUnixFileMode path)
                                                            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                                            "discovery is owner-only"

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
                                                            let readerA = LineReader(first, 16_777_216)
                                                            let readerB = LineReader(second, 16_777_216)
                                                            do! send first message

                                                            let! receivedA =
                                                                receive readerA (fun items ->
                                                                    saw "accepted" items && saw "reply" items)


                                                            Expect.isFalse
                                                                (fst (
                                                                    (receivedA
                                                                     |> List.find (fun item ->
                                                                         kind item = "history_limit"))
                                                                        .TryGetProperty
                                                                        "retained_bytes"
                                                                ))
                                                                "initial connection explicitly clears any history budget condition"

                                                            let accepted =
                                                                receivedA
                                                                |> List.find (fun item -> kind item = "accepted")

                                                            do! send second """{"kind":"sessions","id":"query-b"}"""


                                                            let! receivedB =
                                                                receive readerB (fun items ->
                                                                    query "query-b" items && saw "reply" items)


                                                            Expect.isFalse
                                                                (receivedB
                                                                 |> List.exists (fun item -> kind item = "accepted"))
                                                                "A's receipt is private to A"

                                                            let _, effects =
                                                                ClientState.create root "draft"
                                                                |> (ClientTransition.update 120 40) (
                                                                    ClientEvent.Act(
                                                                        ClientAction.OpenPanel PanelKind.Sessions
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

                                                            Expect.isError
                                                                (Store.openDirectory (
                                                                    Path.Combine(directory, "store")
                                                                ))
                                                                "serve keeps sole store ownership"

                                                            Expect.isTrue
                                                                (File.Exists path)
                                                                "failed second ownership does not disturb the listener"

                                                            return accepted
                                                        }


                                                    Expect.isFalse
                                                        server.IsCompleted
                                                        "disconnecting all clients does not stop serve"

                                                    let! awaited47 = connect path
                                                    use reopened = awaited47
                                                    let reader = LineReader(reopened, 16_777_216)

                                                    let! initial =
                                                        receive reader (fun items ->
                                                            saw "session" items && saw "history_limit" items)


                                                    Expect.isFalse
                                                        (fst (
                                                            (initial
                                                             |> List.find (fun item -> kind item = "history_limit"))
                                                                .TryGetProperty
                                                                "retained_bytes"
                                                        ))
                                                        "reconnect explicitly synchronizes the cleared history budget condition"

                                                    Expect.equal
                                                        ((initial |> List.find (fun item -> kind item = "session"))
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
                                                            (repeated |> List.exists (fun item -> kind item = "reply"))
                                                            "reconnect does not rerun completed input"
                                                })
                                            (fun () ->
                                                task {
                                                    stop.Cancel()
                                                    let! awaited52 = server.WaitAsync(TimeSpan.FromSeconds 5.)
                                                    return awaited52 |> ok
                                                }))

                                    return
                                        Expect.isFalse (File.Exists path) "normal shutdown removes its own discovery"
                                })

                    }
                testCaseTask "context-only admission waits for guidance and retained reply matches stream identity"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let directory = Path.Combine(root, "data")
                                    let path = Path.Combine(directory, "backend.json")
                                    use stop = new CancellationTokenSource()
                                    let server = AgentHost.serve directory stop.Token

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do! waitBackend server path
                                                    let! awaited54 = connect path
                                                    use client = awaited54
                                                    let reader = LineReader(client, 16_777_216)

                                                    do!
                                                        send
                                                            client
                                                            (JsonSerializer.Serialize
                                                                {| kind = "message"
                                                                   id = "context"
                                                                   session = "one"
                                                                   text = "shell output"
                                                                   context_only = true
                                                                   capture =
                                                                    {| command = "printf hi"
                                                                       exit_code = 0 |}
                                                                   workdir = root |})

                                                    let! awaited56 = receive reader (saw "accepted")

                                                    let accepted =
                                                        awaited56 |> List.find (fun item -> kind item = "accepted")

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
                                                                {| kind = "message"
                                                                   id = "guidance"
                                                                   session_id = sessionId
                                                                   text = "hello" |})


                                                    let! events =
                                                        receive reader (fun items ->
                                                            saw "accepted" items && saw "reply" items)

                                                    let reply = events |> List.find (fun item -> kind item = "reply")
                                                    let expected = "stream:" + reply.GetProperty("turn").GetString()

                                                    do!
                                                        send
                                                            client
                                                            (JsonSerializer.Serialize
                                                                {| kind = "history"
                                                                   id = "history"
                                                                   view = "conversation"
                                                                   session_id = sessionId |})


                                                    let! awaited62 =
                                                        receive reader (fun items ->
                                                            items
                                                            |> List.exists (fun item ->
                                                                kind item = "history"
                                                                && requestId item = Some "history"))

                                                    let history =
                                                        awaited62
                                                        |> List.find (fun item ->
                                                            kind item = "history" && requestId item = Some "history")
                                                        |> fun item ->
                                                            item
                                                                .GetProperty("items")
                                                                .GetProperty("entries")
                                                                .EnumerateArray()
                                                            |> Seq.toList

                                                    Expect.isTrue
                                                        (history
                                                         |> List.exists (fun item ->
                                                             match item.TryGetProperty "kind" with
                                                             | true, value -> value.GetString() = "context"
                                                             | _ ->
                                                                 failtestf
                                                                     "history entry lacks kind: %s"
                                                                     (item.GetRawText())))
                                                        "captured shell output is retained as context"

                                                    Expect.isTrue
                                                        (history
                                                         |> List.exists (fun item ->
                                                             item.GetProperty("id").GetString() = expected))
                                                        "assistant entry has the same ID as its live stream"

                                                    let user = history |> List.find (fun item -> kind item = "user")

                                                    return
                                                        Expect.equal
                                                            (user.GetProperty("label").GetString())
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
                                    let discovery = Path.Combine(directory, "backend.json")
                                    use stop = new CancellationTokenSource()
                                    let server = AgentHost.serve directory stop.Token

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do! waitBackend server discovery
                                                    let! awaited65 = connect discovery
                                                    use client = awaited65
                                                    let reader = LineReader(client, 16_777_216)
                                                    let body = String.replicate 18_000 "界"

                                                    let message id target =
                                                        let fields =
                                                            match target with
                                                            | None ->
                                                                [ "session", JsonFixture.value "large"
                                                                  "workdir", JsonFixture.value root ]
                                                            | Some session ->
                                                                [ "session_id", JsonFixture.value session ]

                                                        JsonFixture.objectValue (
                                                            [ "kind", JsonFixture.value "message"
                                                              "id", JsonFixture.value id
                                                              "text", JsonFixture.value body
                                                              "context_only", JsonFixture.boolean true ]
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
                                                            kind item = "accepted" && requestId item = Some "large-0")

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
                                                            |> List.length = 15)

                                                    awaited69 |> ignore
                                                    let seen = Collections.Generic.HashSet<string>()
                                                    let mutable cursor: string option = None
                                                    let mutable paging = true
                                                    let mutable pageNumber = 0

                                                    while paging do
                                                        pageNumber <- pageNumber + 1
                                                        let id = "page-" + string pageNumber

                                                        let fields =
                                                            [ "kind", JsonFixture.value "history"
                                                              "id", JsonFixture.value id
                                                              "view", JsonFixture.value "conversation"
                                                              "session_id", JsonFixture.value session
                                                              "page_size", JsonFixture.integer 20L ]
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

                                                        let payload = reply.GetProperty "items"

                                                        for item in payload.GetProperty("entries").EnumerateArray() do
                                                            let entryId =
                                                                item.GetProperty("id").GetString()
                                                                |> Option.ofObj
                                                                |> Option.defaultValue ""

                                                            Expect.isTrue
                                                                (seen.Add entryId)
                                                                "cursor does not duplicate an item"

                                                        cursor <-
                                                            match payload.TryGetProperty "cursor" with
                                                            | true, value when value.ValueKind = JsonValueKind.String ->
                                                                value.GetString() |> Option.ofObj
                                                            | _ -> None

                                                        paging <- cursor.IsSome

                                                    Expect.equal
                                                        seen.Count
                                                        16
                                                        "every retained context item is visible across byte-bounded pages"

                                                    Expect.isGreaterThan
                                                        pageNumber
                                                        1
                                                        "large output forced multiple pages"

                                                    do!
                                                        send
                                                            client
                                                            (JsonFixture.objectValue
                                                                [ "kind", JsonFixture.value "history"
                                                                  "id", JsonFixture.value "anchored"
                                                                  "view", JsonFixture.value "conversation"
                                                                  "session_id", JsonFixture.value session
                                                                  "around", JsonFixture.value ("input:" + firstInput)
                                                                  "page_size", JsonFixture.integer 20L ]
                                                             |> _.GetRawText())


                                                    let! awaited73 =
                                                        receive
                                                            reader
                                                            (List.exists (fun item ->
                                                                requestId item = Some "anchored"))

                                                    let anchored =
                                                        awaited73
                                                        |> List.find (fun item -> requestId item = Some "anchored")
                                                        |> fun item -> item.GetProperty "items"

                                                    Expect.isTrue
                                                        (ClientJson.array "entries" anchored
                                                         |> List.exists (fun item ->
                                                             ClientJson.text "record" item = firstInput))
                                                        "byte trimming keeps the requested jump target visible"

                                                    Expect.equal
                                                        (ClientJson.text "cursor" anchored)
                                                        ""
                                                        "the anchored page reaches the oldest record"

                                                    do!
                                                        send
                                                            client
                                                            (JsonFixture.objectValue
                                                                [ "kind", JsonFixture.value "history"
                                                                  "id", JsonFixture.value "chunk"
                                                                  "view", JsonFixture.value "record_text"
                                                                  "session_id", JsonFixture.value session
                                                                  "record", JsonFixture.value ("input:" + firstInput)
                                                                  "maximum_bytes", JsonFixture.integer 16_384L ]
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
                                                            kind item = "history" && requestId item = Some "chunk")
                                                        |> fun item -> item.GetProperty "items"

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
                testCaseTask "retained content bytes require Session access"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let directory = Path.Combine(root, "data")
                                    let discovery = Path.Combine(directory, "backend.json")
                                    use stop = new CancellationTokenSource()
                                    let server = AgentHost.serve directory stop.Token

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do! waitBackend server discovery
                                                    let! awaited78 = connect discovery
                                                    use client = awaited78
                                                    let reader = LineReader(client, 16_777_216)

                                                    let source =
                                                        JsonFixture.objectValue
                                                            [ "kind", JsonFixture.value "text"
                                                              "id", JsonFixture.value "sample" ]

                                                    let sendRequest fields =
                                                        task {
                                                            return!
                                                                send
                                                                    client
                                                                    (JsonFixture.objectValue fields |> _.GetRawText())

                                                        }

                                                    do!
                                                        sendRequest
                                                            [ "kind", JsonFixture.value "message"
                                                              "id", JsonFixture.value "owner"
                                                              "session", JsonFixture.value "owner"
                                                              "workdir", JsonFixture.value root
                                                              "text", JsonFixture.value "seed"
                                                              "context_only", JsonFixture.boolean true ]


                                                    let! awaited81 =
                                                        receive reader (fun items ->
                                                            items
                                                            |> List.exists (fun item ->
                                                                kind item = "accepted"
                                                                && requestId item = Some "owner"))

                                                    let accepted =
                                                        awaited81
                                                        |> List.find (fun item ->
                                                            kind item = "accepted" && requestId item = Some "owner")

                                                    let owner =
                                                        accepted.GetProperty("session").GetString()
                                                        |> Option.ofObj
                                                        |> Option.defaultValue ""

                                                    do!
                                                        sendRequest
                                                            [ "kind", JsonFixture.value "workspace"
                                                              "id", JsonFixture.value "capture"
                                                              "operation", JsonFixture.value "capture"
                                                              "session_id", JsonFixture.value owner
                                                              "text", JsonFixture.value "retained secret bytes"
                                                              "source", source ]


                                                    let! awaited83 =
                                                        receive reader (fun items ->
                                                            items
                                                            |> List.exists (fun item ->
                                                                kind item = "workspace"
                                                                && requestId item = Some "capture"))

                                                    let captured =
                                                        awaited83
                                                        |> List.find (fun item ->
                                                            kind item = "workspace"
                                                            && requestId item = Some "capture")
                                                        |> fun item -> item.GetProperty "items"

                                                    let digest =
                                                        captured.GetProperty("digest").GetString()
                                                        |> Option.ofObj
                                                        |> Option.defaultValue ""

                                                    let token =
                                                        captured.GetProperty("token").GetString()
                                                        |> Option.ofObj
                                                        |> Option.defaultValue ""

                                                    do!
                                                        sendRequest
                                                            [ "kind", JsonFixture.value "message"
                                                              "id", JsonFixture.value "attach"
                                                              "session_id", JsonFixture.value owner
                                                              "text", JsonFixture.value "context"
                                                              "context_only", JsonFixture.boolean true
                                                              "captures", HostJson.serializeToElement [ token ] ]


                                                    let! awaited85 =
                                                        receive reader (fun items ->
                                                            items
                                                            |> List.exists (fun item ->
                                                                kind item = "accepted"
                                                                && requestId item = Some "attach"))

                                                    awaited85 |> ignore

                                                    do!
                                                        sendRequest
                                                            [ "kind", JsonFixture.value "history"
                                                              "id", JsonFixture.value "authorized"
                                                              "view", JsonFixture.value "content_bytes"
                                                              "session_id", JsonFixture.value owner
                                                              "digest", JsonFixture.value digest ]


                                                    let! awaited87 =
                                                        receive reader (fun items ->
                                                            items
                                                            |> List.exists (fun item ->
                                                                kind item = "history"
                                                                && requestId item = Some "authorized"))

                                                    let content =
                                                        awaited87
                                                        |> List.find (fun item ->
                                                            kind item = "history"
                                                            && requestId item = Some "authorized")
                                                        |> fun item -> item.GetProperty "items"

                                                    Expect.equal
                                                        (content.GetProperty("text").GetString())
                                                        "retained secret bytes"
                                                        "owner reads exact retained bytes"

                                                    let multibyte = String.replicate 6_000 "界"

                                                    do!
                                                        sendRequest
                                                            [ "kind", JsonFixture.value "workspace"
                                                              "id", JsonFixture.value "capture-utf8"
                                                              "operation", JsonFixture.value "capture"
                                                              "session_id", JsonFixture.value owner
                                                              "text", JsonFixture.value multibyte
                                                              "source", source ]


                                                    let! awaited89 =
                                                        receive reader (fun items ->
                                                            items
                                                            |> List.exists (fun item ->
                                                                kind item = "workspace"
                                                                && requestId item = Some "capture-utf8"))

                                                    let capturedUtf8 =
                                                        awaited89
                                                        |> List.find (fun item ->
                                                            kind item = "workspace"
                                                            && requestId item = Some "capture-utf8")
                                                        |> fun item -> item.GetProperty "items"

                                                    let utf8Digest =
                                                        capturedUtf8.GetProperty("digest").GetString()
                                                        |> Option.ofObj
                                                        |> Option.defaultValue ""

                                                    let utf8Token =
                                                        capturedUtf8.GetProperty("token").GetString()
                                                        |> Option.ofObj
                                                        |> Option.defaultValue ""

                                                    do!
                                                        sendRequest
                                                            [ "kind", JsonFixture.value "message"
                                                              "id", JsonFixture.value "attach-utf8"
                                                              "session_id", JsonFixture.value owner
                                                              "text", JsonFixture.value "context"
                                                              "context_only", JsonFixture.boolean true
                                                              "captures", HostJson.serializeToElement [ utf8Token ] ]


                                                    let! awaited91 =
                                                        receive reader (fun items ->
                                                            items
                                                            |> List.exists (fun item ->
                                                                kind item = "accepted"
                                                                && requestId item = Some "attach-utf8"))

                                                    let attached =
                                                        awaited91
                                                        |> List.find (fun item ->
                                                            kind item = "accepted"
                                                            && requestId item = Some "attach-utf8")

                                                    let recordId =
                                                        attached.GetProperty("input").GetString()
                                                        |> Option.ofObj
                                                        |> Option.get

                                                    let recordPage id offset maximum =
                                                        task {
                                                            do!
                                                                sendRequest
                                                                    [ "kind", JsonFixture.value "history"
                                                                      "id", JsonFixture.value id
                                                                      "view", JsonFixture.value "record_text"
                                                                      "session_id", JsonFixture.value owner
                                                                      "record", JsonFixture.value recordId
                                                                      "maximum_bytes", JsonFixture.integer maximum
                                                                      "offset", JsonFixture.integer offset ]


                                                            let! awaited93 =
                                                                receive reader (fun items ->
                                                                    items
                                                                    |> List.exists (fun item ->
                                                                        requestId item = Some id))

                                                            return
                                                                awaited93
                                                                |> List.find (fun item -> requestId item = Some id)
                                                                |> fun item -> item.GetProperty "items"
                                                        }

                                                    let! firstRecord = recordPage "record-first" 0L 16_384L

                                                    let! nextRecord =
                                                        recordPage
                                                            "record-last"
                                                            (firstRecord.GetProperty("range_end").GetInt64())
                                                            16_384L


                                                    let recordText =
                                                        (firstRecord.GetProperty("text").GetString()
                                                         |> Option.ofObj
                                                         |> Option.get)
                                                        + (nextRecord.GetProperty("text").GetString()
                                                           |> Option.ofObj
                                                           |> Option.get)

                                                    Expect.stringContains
                                                        recordText
                                                        multibyte
                                                        "record text resolves retained bytes beyond the preview"

                                                    Expect.stringStarts
                                                        recordText
                                                        "context"
                                                        "inline source precedes the reference"

                                                    Expect.isTrue
                                                        (nextRecord.GetProperty("complete").GetBoolean())
                                                        "all source parts were read"

                                                    let! smallAscii = recordPage "record-ascii" 0L 1L

                                                    Expect.equal
                                                        (ClientJson.text "text" smallAscii)
                                                        "c"
                                                        "small ASCII ranges honor their byte bound"

                                                    let unicodeOffset =
                                                        int64 (
                                                            Encoding.UTF8.GetByteCount(
                                                                recordText.Substring(
                                                                    0,
                                                                    recordText.IndexOf("界", StringComparison.Ordinal)
                                                                )
                                                            )
                                                        )

                                                    let! smallUnicode = recordPage "record-unicode" unicodeOffset 1L

                                                    Expect.equal
                                                        (ClientJson.text "text" smallUnicode)
                                                        "界"
                                                        "a range smaller than one scalar still makes progress"

                                                    let contentPage id offset =
                                                        task {
                                                            do!
                                                                sendRequest
                                                                    [ "kind", JsonFixture.value "history"
                                                                      "id", JsonFixture.value id
                                                                      "view", JsonFixture.value "content_bytes"
                                                                      "session_id", JsonFixture.value owner
                                                                      "digest", JsonFixture.value utf8Digest
                                                                      "offset", JsonFixture.integer offset ]


                                                            let! awaited99 =
                                                                receive reader (fun items ->
                                                                    items
                                                                    |> List.exists (fun item ->
                                                                        kind item = "history"
                                                                        && requestId item = Some id))

                                                            return
                                                                awaited99
                                                                |> List.find (fun item ->
                                                                    kind item = "history" && requestId item = Some id)
                                                                |> fun item -> item.GetProperty "items"
                                                        }

                                                    let! firstUtf8 = contentPage "utf8-first" 0L
                                                    let firstEnd = firstUtf8.GetProperty("range_end").GetInt64()

                                                    Expect.equal
                                                        firstEnd
                                                        16_383L
                                                        "content page stops at a UTF-8 boundary"

                                                    let! lastUtf8 = contentPage "utf8-last" firstEnd

                                                    let joined =
                                                        (firstUtf8.GetProperty("text").GetString()
                                                         |> Option.ofObj
                                                         |> Option.defaultValue "")
                                                        + (lastUtf8.GetProperty("text").GetString()
                                                           |> Option.ofObj
                                                           |> Option.defaultValue "")

                                                    Expect.equal
                                                        joined
                                                        multibyte
                                                        "continued content pages reconstruct exact text"

                                                    Expect.isTrue
                                                        (lastUtf8.GetProperty("complete").GetBoolean())
                                                        "last content page completes the retained value"

                                                    do!
                                                        sendRequest
                                                            [ "kind", JsonFixture.value "message"
                                                              "id", JsonFixture.value "other"
                                                              "session", JsonFixture.value "other"
                                                              "workdir", JsonFixture.value root
                                                              "text", JsonFixture.value "seed"
                                                              "context_only", JsonFixture.boolean true ]


                                                    let! awaited103 =
                                                        receive reader (fun items ->
                                                            items
                                                            |> List.exists (fun item ->
                                                                kind item = "accepted"
                                                                && requestId item = Some "other"))

                                                    let other =
                                                        awaited103
                                                        |> List.find (fun item ->
                                                            kind item = "accepted" && requestId item = Some "other")
                                                        |> fun item ->
                                                            item.GetProperty("session").GetString()
                                                            |> Option.ofObj
                                                            |> Option.defaultValue ""

                                                    do!
                                                        sendRequest
                                                            [ "kind", JsonFixture.value "history"
                                                              "id", JsonFixture.value "shared-content"
                                                              "view", JsonFixture.value "content_bytes"
                                                              "session_id", JsonFixture.value other
                                                              "digest", JsonFixture.value digest ]


                                                    let! awaited105 =
                                                        receive reader (fun items ->
                                                            items
                                                            |> List.exists (fun item ->
                                                                requestId item = Some "shared-content"))

                                                    let shared =
                                                        awaited105
                                                        |> List.find (fun item ->
                                                            requestId item = Some "shared-content")

                                                    Expect.equal
                                                        (kind shared)
                                                        "history"
                                                        "another Session can read the user's retained content"

                                                    let sharedBytes = shared.GetProperty "items"

                                                    Expect.equal
                                                        (sharedBytes.GetProperty("digest").GetString())
                                                        digest
                                                        "shared read preserves source identity"

                                                    return
                                                        Expect.isGreaterThan
                                                            (sharedBytes.GetProperty("range_end").GetInt64())
                                                            0L
                                                            "shared read returns retained bytes"
                                                })
                                            (fun () ->
                                                task {
                                                    stop.Cancel()
                                                    let! awaited106 = server.WaitAsync(TimeSpan.FromSeconds 5.)
                                                    return awaited106 |> ok
                                                }))
                                })

                    }
                testCaseTask "a new store owner replaces stale discovery and removes its own record"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let directory = Path.Combine(root, "data")
                                    AgentDirectory.initialize directory

                                    let stale =
                                        { instance = Guid.NewGuid().ToString("N")
                                          endpoint = "http://127.0.0.1:1/"
                                          accessKey = String.replicate 64 "a" }

                                    BackendDiscovery.publish directory stale |> ok
                                    use stop = new CancellationTokenSource()
                                    let server = AgentHost.serve directory stop.Token

                                    do!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    let until = DateTime.UtcNow.AddSeconds 5.

                                                    while ((BackendDiscovery.read directory |> ok)
                                                           |> Option.exists (fun record ->
                                                               record.instance = stale.instance))
                                                          && DateTime.UtcNow < until do
                                                        do! System.Threading.Tasks.Task.Delay(5)

                                                    let current =
                                                        (BackendDiscovery.read directory |> ok) |> Option.get

                                                    Expect.notEqual
                                                        current.instance
                                                        stale.instance
                                                        "the lock owner replaces stale discovery"

                                                    return
                                                        Expect.notEqual
                                                            current.accessKey
                                                            stale.accessKey
                                                            "a new instance generates a new key"
                                                })
                                            (fun () ->
                                                task {
                                                    stop.Cancel()
                                                    let! awaited107 = server.WaitAsync(TimeSpan.FromSeconds 5.)
                                                    return awaited107 |> ok
                                                }))

                                    return
                                        Expect.isNone
                                            ((BackendDiscovery.read directory |> ok))
                                            "shutdown removes owned discovery"
                                })

                    } ] ]
