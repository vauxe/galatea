module Galatea.App.ClientCapabilitiesTests

open System
open System.IO
open System.Text.Json
open System.Text
open System.Threading
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 8
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private source = InputSource.User

let private fixture action =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-capabilities-" + Guid.NewGuid().ToString("N"))

    try
        use store = Store.openDirectory directory |> ok

        let binding =
            { model = "fixture"
              dialect = "fixture"
              reasoningEffort = None
              workingDirectory = directory
              tools = Set.ofList [ "first"; "second"; "missing" ]
              readScope = [ directory ]
              writeScope = [] }

        let receipt =
            store.AdmitMessage(
                limits,
                { requestId = "initial"
                  selector = "main"
                  requestedWorkdir = None
                  binding = binding
                  content = Content.text limits "hello" |> ok },
                contextOnly = "fixture"
            )
            |> ok

        action directory store receipt.session
    finally
        if Directory.Exists directory then
            Directory.Delete(directory, true)

let private tool name available =
    { declaration = ToolContracts.declaration name ("Description of " + name) "{\"type\":\"object\"}"
      isAvailable = available
      resources = fun _ _ -> failtest "Inspection must not bind a Call."

      execute = fun _ _ _ -> failtest "Inspection must not execute a tool." }

let private catalog: ClientCapabilities.Catalog =
    { sources = []
      toolSources = Map.empty
      version = "fixture" }

let private request session query cursor size =
    { CapabilityQuery.session_id = SessionId.toText session
      query = query
      cursor = cursor
      page_size = size }

let private inspect store tools session query cursor size =
    ClientCapabilities.handle store tools catalog (request session query cursor size)
    |> Result.map JsonSerializer.SerializeToElement

let private entries (response: JsonElement) =
    response.GetProperty("entries").EnumerateArray() |> Seq.toList

let tests =
    testList
        "client capabilities"
        [ testList
              "unit"
              [ testCase "capability pages share strict wire types with the backend"
                <| fun () ->
                    fixture (fun _ store session ->
                        let data = inspect store [ tool "first" (fun _ -> true) ] session "" None 30 |> ok
                        let page = CapabilityPage.decode data |> ok
                        Expect.equal page.session_id (SessionId.toText session) "typed page retains its owner"
                        Expect.isNonEmpty page.entries "backend output satisfies the shared contract"

                        for field in [ "session_id"; "version"; "binding"; "entries" ] do
                            let node = System.Text.Json.Nodes.JsonNode.Parse(data.GetRawText()) |> nonNull
                            node.AsObject().Remove field |> ignore

                            Expect.isError
                                (CapabilityPage.decode (JsonSerializer.SerializeToElement node))
                                ("missing " + field + " cannot become a default value")

                        for field, badValue in [ "id", "null"; "selected", "\"yes\""; "shortened", "0" ] do
                            let node = System.Text.Json.Nodes.JsonNode.Parse(data.GetRawText()) |> nonNull
                            let entry = (node["entries"] |> nonNull).AsArray()[0] |> nonNull
                            entry[field] <- System.Text.Json.Nodes.JsonNode.Parse badValue

                            Expect.isError
                                (CapabilityPage.decode (JsonSerializer.SerializeToElement node))
                                ("malformed " + field + " cannot enter client state"))
                testCase "AgentHost routes capability inspection without waking the model"
                <| fun () ->
                    let directory = TestPaths.temporaryPath "galatea-capability-host-"

                    try
                        Directory.CreateDirectory directory |> ignore
                        let data = Path.Combine(directory, "data")
                        let session = SessionId.ofSelector "inspect-only" |> ok

                        let message =
                            JsonSerializer.Serialize
                                {| kind = "message"
                                   id = "create"
                                   session = "inspect-only"
                                   workdir = directory
                                   text = "Retained context"
                                   context_only = true |}

                        let query =
                            JsonSerializer.Serialize
                                {| kind = "settings"
                                   id = "inspect"
                                   operation = "capabilities"
                                   session_id = SessionId.toText session |}

                        let attention = """{"kind":"sessions","id":"attention","attention_only":true}"""

                        use input =
                            new MemoryStream(Encoding.UTF8.GetBytes(message + "\n" + query + "\n" + attention + "\n"))

                        use output = new StringWriter()

                        BackendFixture.run data input output CancellationToken.None
                        |> fun task -> task.GetAwaiter().GetResult() |> ok

                        let notifications =
                            output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                            |> Array.map (ClientProtocol.decode 1_048_576 >> ok)

                        let result =
                            notifications
                            |> Array.tryPick (function
                                | Notification.Capabilities("inspect", items) ->
                                    Some(JsonSerializer.SerializeToElement items)
                                | _ -> None)
                            |> Option.defaultWith (fun () ->
                                failtestf "Missing capabilities response: %s" (output.ToString()))

                        Expect.equal
                            (result.GetProperty("session_id").GetString())
                            (SessionId.toText session)
                            "explicit Session target"

                        Expect.isNonEmpty (entries result) "activated host tools are projected"

                        let attentionResult =
                            notifications
                            |> Array.pick (function
                                | Notification.Sessions("attention", items) ->
                                    Some(SessionPage.encode items |> JsonSerializer.SerializeToElement)
                                | _ -> None)

                        Expect.isEmpty (entries attentionResult) "idle context-only Session does not need attention"
                        use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                        Expect.equal (store.ActiveCalls() |> ok) [] "inspection admits no work"
                        Expect.equal (store.BudgetUsage session |> ok) 0L "inspection consumes no model tokens"
                    finally
                        if Directory.Exists directory then
                            Directory.Delete(directory, true)
                testCase "inspection distinguishes selection, availability and missing contracts without executing"
                <| fun () ->
                    fixture (fun _ store session ->
                        let tools =
                            [ tool "first" (fun _ -> false)
                              tool "second" (fun _ -> true)
                              tool "other" (fun _ -> true) ]

                        let result = inspect store tools session "" None 100 |> ok

                        let row name =
                            entries result
                            |> List.find (fun row -> row.GetProperty("name").GetString() = name)

                        Expect.isTrue ((row "first").GetProperty("selected").GetBoolean()) "selected but unavailable"

                        Expect.isFalse
                            ((row "first").GetProperty("available").GetBoolean())
                            "availability uses the adapter"

                        Expect.isTrue ((row "second").GetProperty("available").GetBoolean()) "selected and available"

                        Expect.isFalse
                            ((row "other").GetProperty("selected").GetBoolean())
                            "catalog contains unselected tools"

                        Expect.isFalse
                            ((row "other").GetProperty("available").GetBoolean())
                            "same binding check as execution"

                        Expect.isFalse
                            ((row "missing").GetProperty("available").GetBoolean())
                            "missing selected tool stays visible"

                        Expect.equal
                            ((row "missing").GetProperty("contract_key").ValueKind)
                            JsonValueKind.Null
                            "no invented contract"

                        Expect.isFalse
                            ((row "second").TryGetProperty("offered") |> fst)
                            "availability is not request publication"

                        Expect.equal (store.ActiveCalls() |> ok) [] "inspection records no Calls"

                        let snapshot =
                            ClientPresentation.session limits 4096L (store.SessionStatus session |> ok |> Option.get)

                        Expect.equal
                            snapshot.budget_owner
                            (SessionId.toText session)
                            "unlimited root still owns budget"

                        Expect.isNone snapshot.budget_limit "unlimited total is absent"

                        store.ApplyControl(limits, session, "budget", source, SessionControl.Budget 100L, Instant 1L)
                        |> ok
                        |> ignore

                        let snapshot =
                            { ClientPresentation.session limits 4096L (store.SessionStatus session |> ok |> Option.get) with
                                instance = "fixture" }

                        Expect.equal snapshot.budget_limit (Some 100L) "configured total is explicit"

                        match
                            Protocol.encode (Notification.Session snapshot)
                            |> ClientProtocol.decode 1_048_576
                            |> ok
                        with
                        | Notification.Session roundtrip ->
                            Expect.equal roundtrip snapshot "budget fields survive wire codecs"
                        | _ -> failtest "expected Session snapshot")
                testCase "cursor binds availability, binding and search while paging all entries"
                <| fun () ->
                    fixture (fun directory store session ->
                        let permission = Path.Combine(directory, "available")
                        File.WriteAllText(permission, "")

                        let tools =
                            [ tool "first" (fun _ -> File.Exists permission)
                              tool "second" (fun _ -> true) ]

                        let first = inspect store tools session "" None 1 |> ok
                        let cursor = (first.GetProperty("cursor").GetString() |> Option.ofObj)

                        for raw in
                            [ "null"
                              "[]"
                              "{}"
                              """{"offset":"wrong"}"""
                              """{"offset":1,"identity":false}""" ] do
                            let malformed = Utf8.encode raw |> Convert.ToBase64String

                            Expect.isError
                                (inspect store tools session "" (Some malformed) 1)
                                "malformed cursor is a request error"

                        let second = inspect store tools session "" cursor 1 |> ok
                        Expect.notEqual (entries first).Head (entries second).Head "next page advances"
                        Expect.isError (inspect store tools session "first" cursor 1) "search identity is bound"


                        File.Delete permission

                        Expect.isError
                            (inspect store tools session "" cursor 1)
                            "filesystem availability invalidates cursor"

                        let fresh = inspect store tools session "" None 1 |> ok

                        Expect.notEqual
                            (fresh.GetProperty("version").GetString())
                            (first.GetProperty("version").GetString())
                            "availability changes snapshot version"

                        let cursor = (fresh.GetProperty("cursor").GetString() |> Option.ofObj)

                        store.ApplyControl(
                            limits,
                            session,
                            "bind",
                            source,
                            SessionControl.Bind
                                { BindingChange.empty with
                                    tools = Some(Set.singleton "second") },
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        Expect.isError (inspect store tools session "" cursor 1) "binding invalidates cursor")
                testCase "activation sources and notices are bounded and credentials are excluded"
                <| fun () ->
                    fixture (fun _ store session ->
                        let skills: SkillActivation =
                            { registration = None
                              catalog =
                                [ { name = "example"
                                    description = String.replicate 5000 "x"
                                    source = "/skills/example/SKILL.md"
                                    version = "one" } ]
                              notices =
                                [ { source = "/skills/broken"
                                    reason = "Invalid Skill metadata." } ] }

                        let plugins: PluginActivation = { plugins = []; notices = [] }

                        let mounted =
                            { registrations = [ tool "second" (fun _ -> true) ]
                              close = fun () -> failtest "Inspection must not manage connections." }

                        let options =
                            { prefix = "service"
                              writes = false
                              auth = Some(McpAuth.Environment "PRIVATE_AUTH_ENV")
                              required = false
                              discoveryTimeout = TimeSpan.FromSeconds 1.
                              callTimeout = TimeSpan.FromSeconds 1.
                              transport =
                                McpMountTransport.Http(
                                    4096,
                                    "https://username:password@example.test/api?token=secret#fragment"
                                ) }

                        let catalog =
                            ClientCapabilities.catalog
                                skills
                                plugins
                                [ options, mounted ]
                                [ { options with prefix = "offline" }, "Discovery failed." ]

                        let result =
                            ClientCapabilities.handle store [] catalog (request session "" None 100)
                            |> ok
                            |> JsonSerializer.SerializeToElement

                        let raw = result.GetRawText()

                        for secret in [ "username"; "password"; "token="; "secret"; "fragment"; "PRIVATE_AUTH_ENV" ] do
                            Expect.isFalse (raw.Contains secret) ("excluded " + secret)

                        let rows = entries result

                        let unavailable =
                            rows |> List.find (fun row -> row.GetProperty("name").GetString() = "offline")

                        Expect.equal
                            (unavailable.GetProperty("activation").GetString())
                            "unavailable"
                            "optional failure stays inspectable"

                        Expect.equal
                            (unavailable.GetProperty("reason").GetString())
                            "Discovery failed."
                            "failure reason stays visible"

                        let skill =
                            rows |> List.find (fun row -> row.GetProperty("name").GetString() = "example")

                        Expect.isTrue (skill.GetProperty("shortened").GetBoolean()) "shortened description is marked"

                        Expect.equal
                            (skill.GetProperty("activation").GetString())
                            "activated"
                            "activation is not context loading"

                        Expect.isTrue
                            (rows
                             |> List.exists (fun row -> row.GetProperty("activation").GetString() = "notice"))
                            "activation notices retained"

                        Expect.isLessThan (Utf8.byteCount raw) 524_289 "response bound")
                testCase "inspection accepts retained Sessions, rejects absent targets, and propagates check failure"
                <| fun () ->
                    fixture (fun _ store session ->
                        Expect.isOk
                            (ClientCapabilities.handle store [] catalog (request session "" None 30))
                            "the local user can inspect every retained Session"

                        let absent = SessionId.derive [ "absent" ] |> ok
                        Expect.isError (inspect store [] absent "" None 30) "missing Session is not created"

                        for failure in
                            ([ InvalidOperationException "availability failed"
                               ArgumentException "availability failed"
                               JsonException "availability failed"
                               IOException "availability failed" ]
                            : exn list) do
                            let observed =
                                try
                                    inspect store [ tool "first" (fun _ -> raise failure) ] session "" None 30
                                    |> ignore

                                    None
                                with error ->
                                    Some error

                            Expect.isTrue
                                (observed |> Option.exists (fun error -> obj.ReferenceEquals(error, failure)))
                                "availability faults are not input errors"

                        Expect.isError (inspect store [] session "" None 101) "page bound"

                        store.ApplyControl(limits, session, "close", source, SessionControl.Close, Instant 1L)
                        |> ok
                        |> ignore

                        Expect.isOk (inspect store [] session "" None 30) "ended retained Session remains inspectable") ] ]
