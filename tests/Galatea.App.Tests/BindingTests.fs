module Galatea.App.BindingTests

open System
open System.IO
open System.Text.Json
open Galatea.Protocol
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

let private owner = InputSource.User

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
          requestedWorkdir = None
          binding =
            { model = "initial"
              dialect = "responses"
              reasoningEffort = Some "medium"
              workingDirectory = root
              tools = Set.empty }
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

    match Protocol.decode 1_048_576 (request.RootElement.GetRawText()) with
    | Ok(Request.Control(_, control)) -> ClientControl.admit limits store validate id control
    | Ok _ -> failtest "Expected a control operation."
    | Error error -> Error error.text

let tests =
    testList
        "binding"
        [ testList
              "integration"
              [ testCase "partial binding controls preserve redelivery meaning across later changes and restart"
                <| fun () ->
                    temporary (fun root ->
                        let directory = Path.Combine(root, "data")

                        let validate = BindingValidation.validate configuration.model []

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
                            Expect.equal duplicate.entry first.entry "same accepted Input"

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
                testCase "host browsing uses configured roots independently of Session tools"
                <| fun () ->
                    temporary (fun root ->
                        let first = Path.Combine(root, "first")
                        let second = Path.Combine(root, "second")
                        let hidden = Path.Combine(first, "hidden")

                        for directory in [ first; second; hidden ] do
                            Directory.CreateDirectory directory |> ignore

                        let local = HostFileAuthority.tryCreate first [ hidden ] |> ok

                        let access =
                            { workspace = WorkspaceAccess.WorkingDirectory
                              excluded = [ hidden ]
                              notes = local }

                        let dynamic = HostFileAccess.authorityFor access second |> ok |> Option.get
                        Expect.equal (HostFileAuthority.root dynamic) second "user selects the directory"

                        let fixedRoot =
                            HostFileAccess.authorityFor
                                { access with
                                    workspace = WorkspaceAccess.Root local }
                                second
                            |> ok
                            |> Option.get

                        Expect.equal (HostFileAuthority.root fixedRoot) first "host root remains the ceiling"

                        Expect.isError
                            (HostFilePath.resolve HostFileLimits.defaults fixedRoot first second)
                            "host root excludes unrelated files"

                        Expect.isError
                            (HostFilePath.resolve HostFileLimits.defaults fixedRoot first hidden)
                            "host exclusions still apply"

                        Expect.equal
                            (HostFileAccess.authorityFor
                                { access with
                                    workspace = WorkspaceAccess.Disabled }
                                first
                             |> ok)
                            None
                            "host can disable instruction reads")
                testCase "tool selection controls publication and obsolete path grants are refused"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory (Path.Combine(root, "data")) |> ok
                        let session = admit store root

                        let writer =
                            { declaration = ToolContracts.declaration "mcp_write" "External writer" "{}"
                              prepare =
                                fun _ request ->
                                    Ok
                                        { summary = CallSummary.generic request
                                          resources = CallResources.execution None
                                          run = fun _ _ -> failtest "No dispatch in selection fixture" } }

                        let tools = [ writer; ContentTool.create limits store ]
                        let validate = BindingValidation.validate configuration.model tools

                        control store validate "selected" "\"tools\":[\"mcp_write\",\"open\"]"
                        |> ok
                        |> ignore

                        Expect.isTrue
                            (ToolAdapter.available (store.Session session |> ok |> Option.get) writer)
                            "selected tools are available"

                        control store validate "restricted" "\"tools\":[\"open\"]" |> ok |> ignore
                        let restricted = store.Session session |> ok |> Option.get
                        Expect.isFalse (ToolAdapter.available restricted writer) "unselected writer is unavailable"

                        Expect.equal
                            (ToolAdapter.offered false restricted tools |> List.map _.name)
                            [ "open" ]
                            "retained reads remain selected"

                        for obsolete in [ "\"read_scope\":[]"; "\"write_scope\":[]" ] do
                            Expect.isError
                                (control store validate "obsolete" obsolete)
                                "obsolete grants cannot silently change authority"

                        Expect.equal
                            (store.Session session |> ok |> Option.get)
                            restricted
                            "refused fields leave settings unchanged")
                testCase "a binding change cannot alter an in-flight model request"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory (Path.Combine(root, "data")) |> ok

                        let validate = BindingValidation.validate configuration.model []

                        let session = admit store root
                        let inputs = store.PendingInputs session |> ok

                        let request: TurnRequest =
                            { facts =
                                { session = session
                                  purpose = ModelPurpose.Respond
                                  imageDetailPolicy = ImageDetailPolicy.PerImage
                                  binding = (store.Session session |> ok |> Option.get).binding
                                  prefix = body "instructions"
                                  prefixDigest = "prefix"
                                  tools = []
                                  inputs = inputs |> List.map _.id }
                              conversation = Transcript.appendInputs [] inputs
                              envelopes = [] }

                        let _, observation = store.BeginModelStep(request, Instant 1L) |> ok

                        Expect.isError
                            (control store validate "change" "\"model\":\"other\"")
                            "in-flight request is frozen"

                        store.CommitTurn(
                            limits,
                            observation.id,
                            { items = []
                              envelope = None
                              visibleReasoning = None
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
