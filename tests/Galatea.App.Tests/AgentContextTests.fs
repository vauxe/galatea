module Galatea.App.AgentContextTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 4096L }

let private body text = Content.text limits text |> ok

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-context-" + Guid.NewGuid().ToString("N"))

    let data = Path.Combine(root, "data")
    let work = Path.Combine(root, "work")

    try
        Directory.CreateDirectory work |> ignore
        AgentDirectory.initialize data
        let workspace = LocalAuthority.tryCreate work [] |> ok
        let notes = AgentContext.activateNotes data None
        action data work workspace notes
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private admit (store: Store) work notes =
    store.AdmitMessage(
        limits,
        { requestId = "first"
          selector = "main"
          requestedWorkdir = None
          source =
            { principal = "owner"
              channel = "test"
              origin = InputOrigin.Principal }
          binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = work
              tools = set [ "open"; "search"; "apply_patch" ]
              readScope = [ work; LocalAuthority.root notes ]
              writeScope = [ work; LocalAuthority.root notes ] }
          content = body (String.replicate 4000 "task ") }
    )
    |> ok

let private response text =
    { items = [ ModelItem.Text(body text) ]
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage = ModelUsage.unknown }

let tests =
    testList
        "agent context"
        [ testList
              "integration"
              [ testCase "backend rejects legacy sources before opening a transport or recovering work"
                <| fun () ->
                    for principal, channel in [ "remote", "http"; "operator", "http"; "remote", "local" ] do
                        for ended in [ false; true ] do
                            temporary (fun data work _ _ ->
                                let sessionId =
                                    use store = Store.openDirectory (Path.Combine(data, "store")) |> ok

                                    let receipt =
                                        store.AdmitMessage(
                                            limits,
                                            { requestId = "legacy"
                                              selector = "legacy"
                                              requestedWorkdir = None
                                              source =
                                                { principal = principal
                                                  channel = channel
                                                  origin = InputOrigin.Principal }
                                              binding =
                                                { model = "stub"
                                                  dialect = "stub"
                                                  reasoningEffort = None
                                                  workingDirectory = work
                                                  tools = Set.empty
                                                  readScope = [ work ]
                                                  writeScope = [ work ] }
                                              content = body "Retained task" }
                                        )
                                        |> ok

                                    if ended then
                                        store.ApplyControl(
                                            limits,
                                            receipt.session,
                                            "close",
                                            ClientTransports.operatorSource,
                                            SessionControl.Close,
                                            Instant 1L,
                                            isOperator = true
                                        )
                                        |> ok
                                        |> ignore

                                    receipt.session

                                let mutable opened = false

                                let result =
                                    AgentHost.withTransport
                                        data
                                        false
                                        (fun _ ->
                                            opened <- true
                                            failwith "The transport must not be created.")
                                        CancellationToken.None
                                    |> _.GetAwaiter().GetResult()

                                Expect.isFalse opened "reject before creating a listener"

                                match result with
                                | Error error ->
                                    Expect.stringContains error "unsupported Session sources" "explicit failure"
                                | Ok value -> failtestf "Legacy store started: %A" value

                                use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                                let retained = store.Session sessionId |> ok |> Option.get
                                Expect.equal retained.principal principal "preserve saved source"
                                Expect.equal ((store.Sessions() |> ok).IsEmpty) ended "preserve ended state"
                                Expect.isEmpty (store.Attempts() |> ok) "no recovered execution")
                testCase "prefix combines defaults, optional user instructions, and scoped workspace instructions"
                <| fun () ->
                    temporary (fun data work workspace notes ->
                        use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                        let receipt = admit store work notes
                        let session = store.Session receipt.session |> ok |> Option.get
                        let path = Path.Combine(work, "AGENTS.md")
                        File.WriteAllText(path, "Follow the project checks.")

                        let prefix () =
                            AgentContext.prefix limits data (Some workspace) None (LocalAuthority.root notes) session

                        let first = prefix ()
                        Expect.equal (prefix ()) first "same sources produce the exact same prefix"

                        Expect.stringContains
                            (Content.preview first)
                            "Use tools for actions and observations; do not invent results."
                            "bundled instructions work without a user file"

                        let user = Path.Combine(data, "AGENTS.md")
                        Expect.isFalse (File.Exists user) "initialization does not create user instructions"
                        File.WriteAllText(Path.Combine(data, "seed.md"), "Obsolete instructions.")
                        Expect.equal (prefix ()) first "old seed files are not loaded"

                        File.WriteAllText(user, "In role-play, speak as the librarian Lia.")
                        let customized = prefix ()
                        let text = Content.preview customized
                        Expect.stringContains text "librarian Lia" "user role instructions are included"
                        Expect.stringContains text "do not invent results" "customization preserves built-in rules"

                        let userIndex = text.IndexOf("librarian Lia", StringComparison.Ordinal)

                        let projectIndex =
                            text.IndexOf("Follow the project checks.", StringComparison.Ordinal)

                        Expect.isTrue (userIndex < projectIndex) "user instructions precede project instructions"

                        File.WriteAllText(user, "In role-play, speak as an explorer.")
                        Expect.notEqual (prefix ()) customized "user edits take effect on the next request"
                        File.Delete user
                        Expect.equal (prefix ()) first "removing user instructions restores defaults"

                        Expect.stringContains
                            (Content.preview first)
                            "Follow the project checks."
                            "workspace instructions are included"

                        File.WriteAllText(path, "Use the revised checks.")
                        Expect.notEqual (prefix ()) first "source changes take effect on the next request")
                testCase "existing invalid user instructions fail instead of being skipped"
                <| fun () ->
                    temporary (fun data work workspace notes ->
                        use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                        let session = store.Session (admit store work notes).session |> ok |> Option.get
                        let path = Path.Combine(data, "AGENTS.md")

                        let prefix () =
                            AgentContext.prefix limits data (Some workspace) None (LocalAuthority.root notes) session
                            |> ignore

                        for bytes in [ [| 0xFFuy |]; Array.create 65_537 (byte 'x') ] do
                            File.WriteAllBytes(path, bytes)
                            Expect.throws prefix "malformed or oversized instructions are refused"

                        File.Delete path
                        Directory.CreateDirectory path |> ignore
                        Expect.throws prefix "a directory is not silently treated as a missing file"

                        if not (OperatingSystem.IsWindows()) then
                            Directory.Delete path
                            let source = Path.Combine(data, "other-instructions.md")
                            File.WriteAllText(source, "Linked instructions.")
                            File.CreateSymbolicLink(path, source) |> ignore
                            Expect.throws prefix "linked user instructions are refused")
                testCase "dynamic file tools keep local workspaces separate and share notes"
                <| fun () ->
                    temporary (fun data work _ notes ->
                        let other =
                            Path.Combine(Path.GetDirectoryName work |> Option.ofObj |> Option.get, "other")

                        Directory.CreateDirectory other |> ignore
                        let firstFile = Path.Combine(work, "first.txt")
                        let secondFile = Path.Combine(other, "second.txt")
                        let note = Path.Combine(LocalAuthority.root notes, "index.md")
                        File.WriteAllText(firstFile, "first")
                        File.WriteAllText(secondFile, "second")
                        File.WriteAllText(note, "shared")

                        use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                        let first = admit store work notes

                        let second =
                            store.AdmitMessage(
                                limits,
                                { requestId = "second"
                                  selector = "other"
                                  requestedWorkdir = Some other
                                  source =
                                    { principal = "owner"
                                      channel = "test"
                                      origin = InputOrigin.Principal }
                                  binding =
                                    { model = "test"
                                      dialect = "test"
                                      reasoningEffort = None
                                      workingDirectory = other
                                      tools = set [ "open" ]
                                      readScope = [ other; LocalAuthority.root notes ]
                                      writeScope = [ other; LocalAuthority.root notes ] }
                                  content = body "Task" }
                            )
                            |> ok

                        let binding = (store.Session second.session |> ok |> Option.get).binding
                        let tools = FileTools.create limits store [ notes ] (Some [ data ])
                        let openTool = tools |> List.find (fun tool -> tool.declaration.name = "open")

                        let context =
                            { session = second.session
                              binding = binding
                              callId = CallId.derive [ "dynamic-open" ] |> ok
                              attemptId = AttemptId.derive [ "dynamic-open" ] |> ok
                              kind = AttemptKind.Execute
                              deadline = Instant Int64.MaxValue
                              stream = ignore
                              observeUsage = ignore }

                        let openPath context path =
                            let args = JsonSerializer.Serialize {| path = path |}

                            openTool.execute
                                context
                                { name = "open"
                                  arguments = ExactText.tryCreate 65536L args |> ok }
                                CancellationToken.None
                            |> fun task -> task.GetAwaiter().GetResult()

                        match openPath context secondFile with
                        | CallOutcome.Returned _ -> ()
                        | outcome -> failtestf "own workspace read was refused: %A" outcome

                        match openPath context firstFile with
                        | CallOutcome.Refused _ -> ()
                        | outcome -> failtestf "another workspace was readable: %A" outcome

                        match openPath context note with
                        | CallOutcome.Returned _ -> ()
                        | outcome -> failtestf "shared notes read was refused: %A" outcome

                        Expect.notEqual first.session second.session "the roots are independent")
                testCase "recorded notes survive restart and refresh after compaction"
                <| fun () ->
                    temporary (fun data work workspace notes ->
                        let index = Path.Combine(LocalAuthority.root notes, "index.md")
                        File.WriteAllText(index, "original note")

                        let sessionId, originalInput =
                            use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                            let receipt = admit store work notes
                            let session = store.Session receipt.session |> ok |> Option.get
                            let epoch = store.PresentationEpoch session.id |> ok |> Option.get
                            let content = AgentContext.presentation limits store notes session
                            store.RecordPresentation(limits, session.id, epoch, content) |> ok |> ignore
                            let inputs = store.PendingInputs session.id |> ok

                            let notesInput =
                                inputs |> List.find (fun input -> input.kind = InputKind.Presentation)

                            let request =
                                { session = session.id
                                  purpose = ModelPurpose.Respond
                                  binding = session.binding
                                  prefix =
                                    AgentContext.prefix
                                        limits
                                        data
                                        (Some workspace)
                                        None
                                        (LocalAuthority.root notes)
                                        session
                                  prefixDigest = "prefix"
                                  tools = []
                                  conversation = Transcript.appendInputs [] inputs
                                  envelopes = []
                                  inputs = inputs |> List.map _.id }

                            let _, attempt = store.ClaimTurn(request, "model", Instant 1L) |> ok

                            store.CommitTurn(
                                limits,
                                attempt.id,
                                response "continue later",
                                (fun _ _ -> Error "no tools"),
                                Instant 2L
                            )
                            |> ok
                            |> ignore

                            session.id, notesInput

                        File.WriteAllText(index, "revised note")
                        use reopened = Store.openDirectory (Path.Combine(data, "store")) |> ok

                        Expect.isNone
                            (reopened.PresentationEpoch sessionId |> ok)
                            "restart reuses the recorded presentation"

                        let session = reopened.Session sessionId |> ok |> Option.get
                        let history, envelopes = reopened.Conversation(sessionId, limits) |> ok

                        let request =
                            { session = sessionId
                              purpose = ModelPurpose.Respond
                              binding = session.binding
                              prefix = body "instructions"
                              prefixDigest = "prefix"
                              tools = []
                              conversation = history
                              envelopes = envelopes
                              inputs = [] }

                        let compact =
                            reopened.CompactionRequest(request, history.Length, 128000L, 0, limits)
                            |> ok
                            |> Option.get

                        let _, attempt = reopened.ClaimCompaction(compact, "model", Instant 3L) |> ok

                        reopened.CompleteCompaction(
                            limits,
                            4096L,
                            attempt.id,
                            CallOutcome.Returned(response "The task remains open."),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        let epoch = reopened.PresentationEpoch sessionId |> ok |> Option.get

                        reopened.RecordPresentation(
                            limits,
                            sessionId,
                            epoch,
                            AgentContext.presentation limits reopened notes session
                        )
                        |> ok
                        |> ignore

                        let refreshed =
                            reopened.PendingInputs sessionId
                            |> ok
                            |> List.find (fun input -> input.kind = InputKind.Presentation)

                        Expect.stringContains
                            (Content.preview refreshed.content)
                            "revised note"
                            "new presentation reads current files"

                        Expect.stringContains
                            (Content.preview originalInput.content)
                            "original note"
                            "old recorded content was not rewritten"

                        Expect.notEqual refreshed.id originalInput.id "new epoch appends a different Input")
                testCase "patches across workspace and notes validate every target before writing"
                <| fun () ->
                    temporary (fun data work workspace notes ->
                        use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                        let receipt = admit store work notes
                        let session = store.Session receipt.session |> ok |> Option.get
                        let note = Path.Combine(LocalAuthority.root notes, "index.md")
                        File.WriteAllText(note, "old note")
                        let tools = FileTools.create limits store [ workspace; notes ] None
                        let patch = tools |> List.find (fun tool -> tool.declaration.name = "apply_patch")

                        let badDigest =
                            Utf8.encode "different" |> ContentDigest.compute |> ContentDigest.toText

                        let target = Path.Combine(work, "created.txt")

                        let arguments =
                            JsonSerializer.Serialize
                                {| changes =
                                    [ box
                                          {| kind = "create"
                                             path = target
                                             content = "new" |}
                                      box
                                          {| kind = "update"
                                             path = note
                                             expected_digest = badDigest
                                             old_text = "old"
                                             new_text = "new" |} ] |}

                        let context =
                            { session = session.id
                              binding = session.binding
                              callId = CallId.derive [ "test" ] |> ok
                              attemptId = AttemptId.derive [ "test" ] |> ok
                              kind = AttemptKind.Execute
                              deadline = Instant Int64.MaxValue
                              stream = ignore
                              observeUsage = ignore }

                        let invoke text =
                            patch.execute
                                context
                                { name = "apply_patch"
                                  arguments = ExactText.tryCreate 65536L text |> ok }
                                CancellationToken.None
                            |> fun task -> task.GetAwaiter().GetResult()

                        match invoke arguments with
                        | CallOutcome.Refused _ -> ()
                        | outcome -> failtestf "Expected stale-version refusal, got %A" outcome

                        Expect.isFalse (File.Exists target) "a later bad precondition prevents the earlier create"

                        let digest = File.ReadAllBytes note |> ContentDigest.compute |> ContentDigest.toText

                        match invoke (arguments.Replace(badDigest, digest)) with
                        | CallOutcome.Returned _ -> ()
                        | outcome -> failtestf "%A" outcome

                        Expect.equal (File.ReadAllText target) "new" "workspace creation succeeds"
                        Expect.equal (File.ReadAllText note) "new note" "notes update succeeds in the same patch") ] ]
