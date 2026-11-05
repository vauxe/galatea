namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime

module internal Maintenance =

    let backup directory destination =
        try
            if not (File.Exists(Path.Combine(directory, "store", "agent.sqlite"))) then
                invalidOp "There is no store to back up."

            let config = Config.load directory |> Result.defaultWith invalidOp

            use store =
                Store.openDirectory (Path.Combine(directory, "store"))
                |> Result.defaultWith invalidOp

            let evidence = Shell.evidenceRoots store.Directory

            // A stopped local writer permits evidence capture even when its external effect is unknown.
            let held = ResizeArray<FileStream>()

            use _release =
                { new IDisposable with
                    member _.Dispose() =
                        for handle in held do
                            handle.Dispose() }

            for _, shells in evidence do
                if Directory.Exists shells then
                    if File.GetAttributes(shells).HasFlag FileAttributes.ReparsePoint then
                        invalidOp "Shell evidence directory cannot be a link."

                    for path in Directory.EnumerateDirectories shells do
                        if File.GetAttributes(path).HasFlag FileAttributes.ReparsePoint then
                            invalidOp "Shell evidence directory cannot be a link."

                        try
                            held.Add(
                                new FileStream(
                                    Path.Combine(path, "worker.lock"),
                                    FileMode.OpenOrCreate,
                                    FileAccess.ReadWrite,
                                    FileShare.None
                                )
                            )
                        with :? IOException ->
                            invalidOp ("A local shell worker still owns evidence: " + Path.GetFileName path)
                        // Refuse older workers without the lifetime lock while their stable process identity is live.
                        let statePath = Path.Combine(path, ShellWorkerStore.stateFileName)

                        if File.Exists statePath then
                            let state = ShellWorkerStore.readState path

                            if ShellWorkerProcess.workerAlive state then
                                invalidOp ("A local shell worker is still running: " + Path.GetFileName path)

            let notes =
                config.notesRoot |> Option.defaultValue (Path.Combine(directory, "notes"))

            Backup.createWithEvidence store notes (Path.GetFullPath destination) evidence
        with failure ->
            Error failure.Message

    let restore directory source =
        try
            let limits =
                { maxParts = 32
                  maxInlineUtf8Bytes = 65_536L
                  maxReferencedBytes = 64L * 1024L * 1024L
                  maxPreviewUtf8Bytes = 4096L }

            Backup.restore limits (Path.GetFullPath source) directory
            |> Result.defaultWith invalidOp
            // A restore is an explicit new installation. Use the credential-free
            // profile until the operator configures providers and integrations.
            AgentDirectory.installDefaults directory
            Ok()
        with failure ->
            Error failure.Message
