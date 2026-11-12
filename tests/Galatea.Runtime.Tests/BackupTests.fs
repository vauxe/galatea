module Galatea.Runtime.BackupTests

open System
open System.IO
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private body text = Content.text limits text |> ok

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-backup-" + Guid.NewGuid().ToString("N"))

        try
            let notes = Path.Combine(root, "source", "notes")
            Directory.CreateDirectory notes |> ignore
            File.WriteAllText(Path.Combine(notes, "index.md"), "original notes")
            use store = Store.openDirectory (Path.Combine(root, "source", "store")) |> ok

            let reference =
                store.RetainContent(4096L, "text/plain", None, Utf8.encode "exact bytes") |> ok

            let binding =
                { model = "test"
                  dialect = "test"
                  reasoningEffort = None
                  workingDirectory = root
                  tools = Set.empty }

            let receipt =
                store.AdmitMessage(
                    limits,
                    { requestId = "first"
                      selector = "main"
                      requestedWorkdir = None
                      binding = binding
                      content =
                        AgentContent.tryCreate
                            limits
                            [ ContentPart.Text(ExactText.tryCreate 4096L "work" |> ok)
                              ContentPart.Reference reference ]
                        |> ok }
                )
                |> ok

            return! action root notes store receipt reference
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

let private settings notifications =
    { context = ContextPolicy.defaults
      contentLimits = limits

      model =
        fun _ ->
            { imageDetailPolicy = ImageDetailPolicy.PerImage
              turn =
                fun _ _ _ ->
                    notifications ()

                    Task.FromResult(
                        CallOutcome.Returned
                            { items = []
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.Natural
                              usage = ModelUsage.unknown }
                    ) }
      tools = []
      prefix = fun _ -> body "instructions"

      notify = ignore
      clock = fun () -> Instant 10L
      operationTimeout = TimeSpan.FromSeconds 3.
      inlineResultBytes = 4096L

      limits = ExecutionLimits.defaults }

let tests =
    testList
        "backup"
        [ testList
              "integration"
              [ testCaseTask "snapshot round trip preserves content and notes and restores Sessions paused"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root notes store receipt reference ->
                                task {
                                    return!
                                        task {
                                            let originalEpoch =
                                                store.PresentationEpoch receipt.session |> ok |> Option.get

                                            store.RecordPresentation(limits, receipt.session, originalEpoch) |> ok
                                            let archive = Path.Combine(root, "backup")
                                            Backup.create store notes archive |> ok

                                            Expect.isFalse
                                                (store.Controls receipt.session |> ok).paused
                                                "snapshot does not pause the source"

                                            File.WriteAllText(Path.Combine(notes, "index.md"), "later notes")
                                            let destination = Path.Combine(root, "restored")
                                            Backup.restore limits archive destination |> ok

                                            use restored =
                                                Store.openDirectory (Path.Combine(destination, "store")) |> ok

                                            Expect.equal
                                                (File.ReadAllText(Path.Combine(destination, "notes", "index.md")))
                                                "original notes"
                                                "notes come from the snapshot"

                                            Expect.equal
                                                (restored.ReadContent(reference, 0L, 100, 4096) |> ok |> Utf8.decode)
                                                "exact bytes"
                                                "references still resolve to verified bytes"

                                            Expect.isTrue
                                                (restored.Controls receipt.session |> ok).paused
                                                "restored state is paused"

                                            let restoredEpoch =
                                                restored.PresentationEpoch receipt.session |> ok |> Option.get

                                            Expect.notEqual
                                                restoredEpoch
                                                originalEpoch
                                                "restore starts a new presentation even before another summary"

                                            restored.RecordPresentation(limits, receipt.session, restoredEpoch) |> ok

                                            Expect.isNone
                                                (restored.PresentationEpoch receipt.session |> ok)
                                                "restored presentation is recorded once"

                                            let ready =
                                                restored.PendingInputs receipt.session
                                                |> ok
                                                |> List.filter (fun input -> input.kind = InputKind.Presentation)

                                            Expect.isEmpty ready "restoration does not inject note files into context"
                                            let mutable invoked = false
                                            let execution = Execution(restored, settings (fun () -> invoked <- true))
                                            execution.Recover()

                                            do! execution.RunUntilIdle(receipt.session, CancellationToken.None)


                                            Expect.isFalse
                                                invoked
                                                "opening restored data does not execute pending work"

                                            Expect.isFalse
                                                execution.HasPendingWork
                                                "paused restored work does not keep an idle host alive"

                                            return
                                                Expect.isTrue
                                                    (restored.PendingInputs receipt.session
                                                     |> ok
                                                     |> List.exists (fun input -> input.id = receipt.entry))
                                                    "pending input survives unchanged"
                                        }
                                })

                    }
                testCaseTask "restored unknown tool work can be observed but never blindly replayed"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root notes store receipt _ ->
                                task {
                                    return!
                                        task {
                                            let declaration =
                                                { name = "work"
                                                  description = "work"
                                                  inputSchema = ExactText.tryCreate 4096L "{}" |> ok
                                                  contractKey = "work" }

                                            store.ApplyControl(
                                                limits,
                                                receipt.session,
                                                "grant-work",
                                                (InputSource.User),
                                                SessionControl.Bind
                                                    { BindingChange.empty with
                                                        tools = Some(set [ "work" ]) },
                                                Instant 0L
                                            )
                                            |> ok
                                            |> ignore

                                            let session = store.Session receipt.session |> ok |> Option.get
                                            let inputs = store.PendingInputs session.id |> ok

                                            let request =
                                                { facts =
                                                    { session = session.id
                                                      purpose = ModelPurpose.Respond
                                                      imageDetailPolicy = ImageDetailPolicy.PerImage
                                                      binding =
                                                        { session.binding with
                                                            tools = set [ "work" ] }
                                                      prefix = body "instructions"
                                                      prefixDigest = "prefix"
                                                      tools = [ declaration ]
                                                      inputs = inputs |> List.map _.id }
                                                  conversation = Transcript.appendInputs [] inputs
                                                  envelopes = [] }

                                            let _, model = store.BeginModelStep(request, Instant 1L) |> ok

                                            let tool =
                                                { providerCallId = "external"
                                                  name = "work"
                                                  arguments = ExactText.tryCreate 4096L "{}" |> ok }

                                            let response =
                                                { items = [ ModelItem.ToolCall tool ]
                                                  envelope = None
                                                  visibleReasoning = None
                                                  stopReason = StopReason.ToolUse
                                                  usage = ModelUsage.unknown }

                                            let _, calls, _ =
                                                store.CommitTurn(
                                                    limits,
                                                    model.id,
                                                    response,
                                                    (fun _ _ -> Ok(CallResources.execution None)),
                                                    Instant 2L
                                                )
                                                |> ok

                                            store.StartTool(calls.Head.id, Instant 3L) |> ok |> ignore
                                            let archive = Path.Combine(root, "backup")
                                            Backup.create store notes archive |> ok
                                            let destination = Path.Combine(root, "restored")
                                            Backup.restore limits archive destination |> ok

                                            use restored =
                                                Store.openDirectory (Path.Combine(destination, "store")) |> ok

                                            let mutable executed = false

                                            let adapter =
                                                { declaration = declaration
                                                  summarize = CallSummary.generic
                                                  prepare =
                                                    fun _ _ ->
                                                        Ok
                                                            { resources = CallResources.execution None
                                                              run =
                                                                fun _ _ ->
                                                                    executed <- true

                                                                    Task.FromResult(
                                                                        CallOutcome.Indeterminate(
                                                                            Problem.create (body "unknown")
                                                                        )
                                                                    ) } }

                                            let execution =
                                                Execution(
                                                    restored,
                                                    { settings (fun () -> failwith "unexpected model") with
                                                        tools = [ adapter ] }
                                                )

                                            execution.Recover()

                                            do! execution.RunUntilIdle(receipt.session, CancellationToken.None)


                                            Expect.equal
                                                (restored.CallState calls.Head.id |> ok)
                                                CallState.Blocked
                                                "interrupted external work remains unknown"

                                            return
                                                Expect.isFalse
                                                    executed
                                                    "restart does not execute an interrupted operation"
                                        }
                                })

                    }
                testCaseTask "corrupt bytes and existing destinations fail without publishing partial data"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root notes store _ _ ->
                                task {
                                    let archive = Path.Combine(root, "backup")
                                    Backup.create store notes archive |> ok

                                    Expect.isError
                                        (Backup.create store notes archive)
                                        "backup never replaces an existing destination"

                                    File.WriteAllText(Path.Combine(archive, "notes", "index.md"), "corrupted")
                                    let destination = Path.Combine(root, "restored")

                                    Expect.isError
                                        (Backup.restore limits archive destination)
                                        "digest mismatch is rejected"

                                    Expect.isFalse
                                        (Directory.Exists destination)
                                        "failed verification leaves no published restore"

                                    return
                                        Expect.equal
                                            (File.ReadAllText(Path.Combine(notes, "index.md")))
                                            "original notes"
                                            "source remains intact"
                                })

                    }
                testCaseTask "a manifest cannot escape the restore directory"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root notes store _ _ ->
                                task {
                                    let archive = Path.Combine(root, "backup")
                                    Backup.create store notes archive |> ok
                                    let path = Path.Combine(archive, "manifest.json")
                                    let manifest = JsonNode.Parse(File.ReadAllText path) |> Option.ofObj |> Option.get
                                    let files = manifest["files"] |> nonNull |> (fun node -> node.AsArray())

                                    let note =
                                        files
                                        |> Seq.map nonNull
                                        |> Seq.find (fun node ->
                                            node["path"]
                                            |> nonNull
                                            |> fun value -> value.GetValue<string>() = "notes/index.md")

                                    note["path"] <- JsonValue.Create "../escaped"
                                    File.WriteAllText(path, manifest.ToJsonString())
                                    let destination = Path.Combine(root, "restored")

                                    Expect.isError
                                        (Backup.restore limits archive destination)
                                        "path traversal is rejected"

                                    Expect.isFalse (Directory.Exists destination) "failed restore is not published"

                                    return
                                        Expect.isFalse
                                            (File.Exists(Path.Combine(root, "escaped")))
                                            "no file escapes the staging directory"
                                })

                    }
                testCaseTask "notes links are refused rather than copied from outside the notes root"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsWindows()) then
                            do!
                                temporary (fun root notes store _ _ ->
                                    task {
                                        let secret = Path.Combine(root, "outside.txt")
                                        File.WriteAllText(secret, "outside")
                                        File.CreateSymbolicLink(Path.Combine(notes, "linked.md"), secret) |> ignore
                                        let archive = Path.Combine(root, "backup")

                                        Expect.isError
                                            (Backup.create store notes archive)
                                            "links do not expand the backup boundary"

                                        return
                                            Expect.isFalse (Directory.Exists archive) "failed backup is not published"
                                    })

                    } ] ]
