module Galatea.App.BindingTests

open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private body text = Content.text limits text |> ok

let private owner =
    { principal = "owner"
      channel = "local"
      origin = InputOrigin.Principal }

let private configuration =
    Config.parse """{"model":{"kind":"openai-responses","model":"initial","key_env":"UNUSED_TEST_KEY"}}"""
    |> ok

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-bind-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private admit (store: Store) root =
    store.AdmitMessage(
        limits,
        { requestId = "message"
          selector = "main"
          source = owner
          requestedWorkdir = None
          binding =
            { model = "initial"
              dialect = "responses"
              reasoningEffort = Some "medium"
              workingDirectory = root
              tools = Set.empty
              readScope = [ root ]
              writeScope = [] }
          content = body "Task" }
    )
    |> ok
    |> _.session

let private control store validate id fields =
    use request =
        JsonDocument.Parse(
            "{\"kind\":\"control\",\"id\":\""
            + id
            + "\",\"session\":\"main\",\"control\":\"bind\","
            + fields
            + "}"
        )

    ClientControl.admit limits store owner true validate id request.RootElement

let tests =
    testList
        "binding"
        [ testList
              "integration"
              [ testCase "partial binding controls preserve redelivery meaning across later changes and restart"
                <| fun () ->
                    temporary (fun root ->
                        let directory = Path.Combine(root, "data")
                        let authority = LocalAuthority.tryCreate root [ directory ] |> ok

                        let validate =
                            ClientBinding.validate configuration.model (Some authority) [ authority ] []

                        let session, first =
                            use store = Store.openDirectory directory |> ok
                            let session = admit store root
                            let first = control store validate "one" "\"model\":\"other\"" |> ok
                            let binding = (store.Session session |> ok |> Option.get).binding
                            Expect.equal binding.model "other" "model changed"
                            Expect.equal binding.reasoningEffort (Some "medium") "omitted effort is preserved"

                            control store validate "two" "\"model\":\"newest\",\"reasoning_effort\":null"
                            |> ok
                            |> ignore

                            let duplicate = control store validate "one" "\"model\":\"other\"" |> ok
                            Expect.isTrue duplicate.duplicate "redelivery uses its original request meaning"
                            Expect.equal duplicate.input first.input "same accepted Input"

                            Expect.equal
                                (store.Session session |> ok |> Option.get).binding.model
                                "newest"
                                "redelivery does not overwrite later binding"

                            Expect.isError
                                (control store validate "one" "\"model\":\"different\"")
                                "changed payload is rejected"

                            session, first

                        use store = Store.openDirectory directory |> ok
                        let binding = (store.Session session |> ok |> Option.get).binding
                        Expect.equal binding.model "newest" "binding persisted"
                        Expect.isNone binding.reasoningEffort "explicit null clears provider reasoning override"
                        let duplicate = control store validate "one" "\"model\":\"other\"" |> ok
                        Expect.equal duplicate.position first.position "restart preserves original receipt")
                testCase "scope changes preserve grants while publication follows workspace and notes authority"
                <| fun () ->
                    temporary (fun root ->
                        let work = Path.Combine(root, "work")
                        let notes = Path.Combine(work, "private", "notes")
                        let forbidden = Path.Combine(work, "private")

                        for path in [ work; notes; forbidden ] do
                            Directory.CreateDirectory path |> ignore

                        let local = LocalAuthority.tryCreate work [ forbidden ] |> ok
                        let notesAuthority = LocalAuthority.tryCreate notes [] |> ok
                        use store = Store.openDirectory (Path.Combine(root, "data")) |> ok
                        let session = admit store work

                        let writer: ToolAdapter =
                            { declaration = BuiltinTools.declaration "mcp_write" "External writer" "{}"
                              isAvailable = ClientBinding.workspaceWritable (Some local)
                              bind = ToolAdapter.binding "writer" ReplayPolicy.AtMostOnce (fun _ _ -> Ok None)
                              execute = (fun _ _ _ -> failtest "must not execute")
                              reconcile = None }

                        let tools = writer :: FileTools.create limits store [ local; notesAuthority ]

                        let validate =
                            ClientBinding.validate configuration.model (Some local) [ local; notesAuthority ] tools

                        let update =
                            JsonSerializer.Serialize
                                {| read_scope = [ work; notes ]
                                   write_scope = [ notes ]
                                   tools = [ "mcp_write"; "apply_patch"; "open" ] |}

                        control store validate "scope" (update.Substring(1, update.Length - 2))
                        |> ok
                        |> ignore

                        let binding = (store.Session session |> ok |> Option.get).binding

                        Expect.isTrue (binding.tools.Contains "mcp_write") "scope changes preserve the tool grant"

                        Expect.isFalse
                            (ToolAdapter.available binding writer)
                            "notes access does not grant external writes"

                        Expect.isTrue
                            (ToolAdapter.offered None binding tools
                             |> List.exists (fun tool -> tool.name = "apply_patch"))
                            "authorized note editing remains available"

                        control store validate "read-only" "\"write_scope\":[]" |> ok |> ignore
                        let readOnly = (store.Session session |> ok |> Option.get).binding
                        Expect.equal readOnly.tools binding.tools "omitted tools remain unchanged"
                        Expect.isFalse (ToolAdapter.available readOnly writer) "external writes withheld"

                        Expect.isFalse
                            (ToolAdapter.offered None readOnly tools
                             |> List.exists (fun tool -> tool.name = "apply_patch"))
                            "patch withheld"

                        let restore = JsonSerializer.Serialize {| write_scope = [ work; notes ] |}

                        control store validate "write" (restore.Substring(1, restore.Length - 2))
                        |> ok
                        |> ignore

                        let writable = (store.Session session |> ok |> Option.get).binding
                        Expect.equal writable.tools binding.tools "scope restoration never invents grants"
                        Expect.isTrue (ToolAdapter.available writable writer) "external writes restored"

                        Expect.isTrue
                            (ToolAdapter.offered None writable tools
                             |> List.exists (fun tool -> tool.name = "apply_patch"))
                            "patch restored"

                        let forbiddenScope = JsonSerializer.Serialize {| read_scope = [ forbidden ] |}

                        Expect.isError
                            (control store validate "bad" (forbiddenScope.Substring(1, forbiddenScope.Length - 2)))
                            "excluded paths stay inaccessible"

                        Expect.isError
                            (control store validate "relative" "\"workdir\":\"relative\"")
                            "workdir remains absolute")
                testCase "a binding change cannot alter an in-flight model request"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory (Path.Combine(root, "data")) |> ok
                        let authority = LocalAuthority.tryCreate root [] |> ok

                        let validate =
                            ClientBinding.validate configuration.model (Some authority) [ authority ] []

                        let session = admit store root
                        let inputs = store.PendingInputs session |> ok

                        let request: TurnRequest =
                            { session = session
                              purpose = ModelPurpose.Respond
                              binding = (store.Session session |> ok |> Option.get).binding
                              prefix = body "instructions"
                              prefixDigest = "prefix"
                              tools = []
                              envelopes = []
                              inputs = inputs |> List.map _.id
                              conversation = Transcript.appendInputs [] inputs }

                        let _, attempt = store.ClaimTurn(request, "model", Instant 1L) |> ok

                        Expect.isError
                            (control store validate "change" "\"model\":\"other\"")
                            "in-flight request is frozen"

                        store.CommitTurn(
                            limits,
                            attempt.id,
                            { items = []
                              envelope = None
                              stopReason = StopReason.Natural
                              usage = ModelUsage.unknown },
                            (fun _ _ -> Error "no tools"),
                            Instant 2L
                        )
                        |> ok
                        |> ignore

                        control store validate "change" "\"model\":\"other\"" |> ok |> ignore

                        Expect.equal
                            (store.Session session |> ok |> Option.get).binding.model
                            "other"
                            "same previously refused request works at a turn boundary") ] ]
