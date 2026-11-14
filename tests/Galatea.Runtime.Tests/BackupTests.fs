module Galatea.Runtime.BackupTests

open System
open System.IO
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture

let private setup root =
    let notes = Path.Combine(root, "source", "notes")
    Directory.CreateDirectory notes |> ignore
    File.WriteAllText(Path.Combine(notes, "index.md"), "original notes")
    let store = Store.openDirectory (Path.Combine(root, "source", "store")) |> ok

    let reference =
        store.RetainContent(4096L, "text/plain", None, Utf8.encode "exact bytes") |> ok

    let content =
        AgentContent.tryCreate limits [ ContentPart.Text(exact "work"); ContentPart.Reference reference ]
        |> ok

    let receipt = admitContent store (binding root []) "main" "first" content
    notes, store, receipt, reference

let private backupTest name run =
    testCaseTask name (fun () ->
        temporary (fun root ->
            task {
                let notes, store, receipt, reference = setup root
                use _owned = store
                do! run root notes store receipt reference
            }))

let private backupCase name run =
    testCase name (fun () ->
        temporarySync (fun root ->
            let notes, store, receipt, reference = setup root
            use _owned = store
            run root notes store receipt reference))

let private settings notifications =
    { execSettings
          []
          (modelTurn (fun _ _ _ ->
              notifications ()
              Task.FromResult(CallOutcome.Returned(response [])))) with
        clock = fun () -> Instant 10L
        operationTimeout = TimeSpan.FromSeconds 3. }

let tests =
    testList
        "backup"
        [ testList
              "integration"
              [ backupTest
                    "snapshot round trip preserves content and notes and restores Sessions paused"
                    (fun root notes store receipt reference ->
                        task {
                            let originalEpoch = store.PresentationEpoch receipt.session |> ok |> Option.get
                            store.RecordPresentation(limits, receipt.session, originalEpoch) |> ok
                            let archive = Path.Combine(root, "backup")
                            Backup.create store notes archive |> ok

                            Expect.isFalse
                                (store.Controls receipt.session |> ok).paused
                                "snapshot does not pause the source"

                            File.WriteAllText(Path.Combine(notes, "index.md"), "later notes")
                            let destination = Path.Combine(root, "restored")
                            Backup.restore limits archive destination |> ok
                            use restored = Store.openDirectory (Path.Combine(destination, "store")) |> ok

                            Expect.equal
                                (File.ReadAllText(Path.Combine(destination, "notes", "index.md")))
                                "original notes"
                                "notes come from snapshot"

                            Expect.equal
                                (restored.ReadContent(reference, 0L, 100, 4096) |> ok |> Utf8.decode)
                                "exact bytes"
                                "references resolve"

                            Expect.isTrue (restored.Controls receipt.session |> ok).paused "restored state is paused"

                            let restoredEpoch = restored.PresentationEpoch receipt.session |> ok |> Option.get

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

                            Expect.isFalse invoked "opening restored data does not execute pending work"

                            Expect.isFalse
                                execution.HasPendingWork
                                "paused restored work does not keep an idle host alive"

                            Expect.isTrue
                                (restored.PendingInputs receipt.session
                                 |> ok
                                 |> List.exists (fun input -> input.id = receipt.entry))
                                "pending input survives unchanged"
                        })
                backupTest
                    "restored unknown tool work can be observed but never blindly replayed"
                    (fun root notes store receipt _ ->
                        task {
                            controlAt
                                store
                                receipt.session
                                "grant-work"
                                (Instant 0L)
                                (SessionControl.Bind
                                    { BindingChange.empty with
                                        tools = Some(set [ "work" ]) })
                            |> ignore

                            let _, model =
                                store.BeginModelStep(
                                    sessionRequest store receipt.session [ declaration "work" ],
                                    Instant 1L
                                )
                                |> ok

                            let turnReply =
                                { response [ toolCallArgs "external" "work" "{}" ] with
                                    stopReason = StopReason.ToolUse }

                            let _, calls, _ =
                                store.CommitTurn(limits, model.id, turnReply, allowExec, Instant 2L) |> ok

                            store.StartTool(calls.Head.id, Instant 3L) |> ok |> ignore

                            let archive = Path.Combine(root, "backup")
                            Backup.create store notes archive |> ok
                            let destination = Path.Combine(root, "restored")
                            Backup.restore limits archive destination |> ok
                            use restored = Store.openDirectory (Path.Combine(destination, "store")) |> ok

                            let mutable executed = false

                            let adapter =
                                simpleTool "work" (fun _ _ _ ->
                                    executed <- true
                                    Task.FromResult(CallOutcome.Indeterminate(Problem.create (body "unknown"))))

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

                            Expect.isFalse executed "restart does not execute an interrupted operation"
                        })
                backupCase
                    "path refusals leave existing destinations and source data unchanged"
                    (fun root notes store _ _ ->
                        let archive = Path.Combine(root, "backup")
                        let existing = Path.Combine(root, "existing")
                        File.WriteAllText(existing, "keep")

                        for notePath, destination in
                            [ "relative-notes", archive
                              notes, "relative-backup"
                              notes, Path.Combine(store.Directory, "backup")
                              notes, Path.Combine(notes, "backup")
                              notes, existing ] do
                            Expect.isError
                                (Backup.create store notePath destination)
                                "invalid backup paths are refused"

                        Backup.create store notes archive |> ok

                        for source, destination in
                            [ "relative-backup", Path.Combine(root, "restored")
                              archive, "relative-restored"
                              archive, Path.Combine(archive, "restored")
                              archive, existing ] do
                            Expect.isError
                                (Backup.restore limits source destination)
                                "invalid restore paths are refused"

                        Expect.equal (File.ReadAllText existing) "keep" "a destination file is never replaced"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(notes, "index.md")))
                            "original notes"
                            "refusals preserve source notes")
                backupCase
                    "malformed manifest is an operation failure without publishing a restore"
                    (fun root notes store _ _ ->
                        let archive = Path.Combine(root, "backup")
                        Backup.create store notes archive |> ok
                        File.WriteAllText(Path.Combine(archive, "manifest.json"), "{")
                        let destination = Path.Combine(root, "restored")

                        Expect.equal
                            (Backup.restore limits archive destination)
                            (Error "Backup manifest is malformed.")
                            "external backup data fails at the restore boundary"

                        Expect.isFalse (Directory.Exists destination) "malformed data is never published"
                        Expect.isEmpty (Directory.GetDirectories(root, "restored.*.tmp")) "staging is removed")
                backupCase
                    "source Store corruption stays fatal and removes unpublished staging"
                    (fun root notes store _ _ ->
                        store.WithConnection(fun connection ->
                            use command = connection.CreateCommand()
                            command.CommandText <- "UPDATE content_objects SET digest = 'invalid';"
                            command.ExecuteNonQuery() |> ignore)

                        let archive = Path.Combine(root, "backup")

                        Expect.throwsT<StoreFailure>
                            (fun () -> Backup.create store notes archive |> ignore)
                            "a corrupt live Store is not an ordinary failed backup"

                        Expect.isFalse (Directory.Exists archive) "fatal corruption is never published"
                        Expect.isEmpty (Directory.GetDirectories(root, "backup.*.tmp")) "staging is removed")
                backupCase
                    "corrupt bytes and existing destinations fail without publishing partial data"
                    (fun root notes store _ _ ->
                        let archive = Path.Combine(root, "backup")
                        Backup.create store notes archive |> ok

                        Expect.isError
                            (Backup.create store notes archive)
                            "backup never replaces an existing destination"

                        File.WriteAllText(Path.Combine(archive, "notes", "index.md"), "corrupted")
                        let destination = Path.Combine(root, "restored")
                        Expect.isError (Backup.restore limits archive destination) "digest mismatch is rejected"
                        Expect.isFalse (Directory.Exists destination) "failed verification leaves no published restore"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(notes, "index.md")))
                            "original notes"
                            "source remains intact")
                backupCase "a manifest cannot escape the restore directory" (fun root notes store _ _ ->
                    let archive = Path.Combine(root, "backup")
                    Backup.create store notes archive |> ok
                    let path = Path.Combine(archive, "manifest.json")
                    let manifest = JsonNode.Parse(File.ReadAllText path) |> nonNull
                    let files = (manifest["files"] |> nonNull).AsArray()

                    let note =
                        files
                        |> Seq.map nonNull
                        |> Seq.find (fun node -> (node["path"] |> nonNull).GetValue<string>() = "notes/index.md")

                    note["path"] <- JsonValue.Create "../escaped"
                    File.WriteAllText(path, manifest.ToJsonString())
                    let destination = Path.Combine(root, "restored")

                    Expect.isError (Backup.restore limits archive destination) "path traversal is rejected"
                    Expect.isFalse (Directory.Exists destination) "failed restore is not published"
                    Expect.isFalse (File.Exists(Path.Combine(root, "escaped"))) "no file escapes the staging directory")
                backupCase
                    "notes links are refused rather than copied from outside the notes root"
                    (fun root notes store _ _ ->
                        if not (OperatingSystem.IsWindows()) then
                            let secret = Path.Combine(root, "outside.txt")
                            File.WriteAllText(secret, "outside")
                            File.CreateSymbolicLink(Path.Combine(notes, "linked.md"), secret) |> ignore
                            let archive = Path.Combine(root, "backup")

                            Expect.isError
                                (Backup.create store notes archive)
                                "links do not expand the backup boundary"

                            Expect.isFalse (Directory.Exists archive) "failed backup is not published") ] ]
